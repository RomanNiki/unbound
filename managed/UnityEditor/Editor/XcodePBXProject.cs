using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace UnityEditor.iOS.Xcode
{
    public enum PBXSourceTree
    {
        Absolute = 0,
        Source = 1,
        Group = 2,
        Build = 3,
        Developer = 4,
        Sdk = 5,
    }

    internal abstract class PbxNode { }

    internal sealed class PbxString : PbxNode
    {
        public string Value;
        public PbxString(string value) { Value = value ?? string.Empty; }
    }

    internal sealed class PbxArray : PbxNode
    {
        public readonly List<PbxNode> Values = new List<PbxNode>();

        public bool ContainsString(string s)
        {
            for (int i = 0; i < Values.Count; i++)
                if (Values[i] is PbxString ps && ps.Value == s)
                    return true;
            return false;
        }

        public void AddUniqueString(string s)
        {
            if (!ContainsString(s))
                Values.Add(new PbxString(s));
        }

        public void RemoveString(string s)
        {
            Values.RemoveAll(v => v is PbxString ps && ps.Value == s);
        }

        public List<string> ToStringList()
        {
            var list = new List<string>(Values.Count);
            for (int i = 0; i < Values.Count; i++)
                if (Values[i] is PbxString ps)
                    list.Add(ps.Value);
            return list;
        }
    }

    internal sealed class PbxDict : PbxNode
    {
        public readonly List<string> KeyOrder = new List<string>();
        public readonly Dictionary<string, PbxNode> Entries = new Dictionary<string, PbxNode>(StringComparer.Ordinal);

        public PbxNode this[string key]
        {
            get => Entries.TryGetValue(key, out var val) ? val : null;
            set
            {
                if (value == null)
                {
                    Remove(key);
                    return;
                }
                if (!Entries.ContainsKey(key))
                    KeyOrder.Add(key);
                Entries[key] = value;
            }
        }

        public bool ContainsKey(string key) => Entries.ContainsKey(key);

        public void Remove(string key)
        {
            if (Entries.Remove(key))
                KeyOrder.Remove(key);
        }

        public string GetString(string key) => this[key] is PbxString ps ? ps.Value : null;

        public void SetString(string key, string value) => this[key] = new PbxString(value);

        public PbxDict GetDict(string key) => this[key] as PbxDict;

        public PbxDict GetOrCreateDict(string key)
        {
            if (this[key] is PbxDict d) return d;
            var created = new PbxDict();
            this[key] = created;
            return created;
        }

        public PbxArray GetArray(string key) => this[key] as PbxArray;

        public PbxArray GetOrCreateArray(string key)
        {
            if (this[key] is PbxArray a) return a;
            var created = new PbxArray();
            this[key] = created;
            return created;
        }
    }

    internal sealed class PbxParser
    {
        readonly string m_Src;
        int m_Pos;

        PbxParser(string src) { m_Src = src ?? string.Empty; }

        public static PbxDict Parse(string src)
        {
            var parser = new PbxParser(src);
            parser.SkipWhitespaceAndComments();
            return parser.ParseDict();
        }

        void SkipWhitespaceAndComments()
        {
            while (m_Pos < m_Src.Length)
            {
                char c = m_Src[m_Pos];
                if (char.IsWhiteSpace(c))
                {
                    m_Pos++;
                    continue;
                }
                if (c == '/' && m_Pos + 1 < m_Src.Length)
                {
                    char next = m_Src[m_Pos + 1];
                    if (next == '/')
                    {
                        m_Pos += 2;
                        while (m_Pos < m_Src.Length && m_Src[m_Pos] != '\n')
                            m_Pos++;
                        continue;
                    }
                    if (next == '*')
                    {
                        m_Pos += 2;
                        while (m_Pos + 1 < m_Src.Length && !(m_Src[m_Pos] == '*' && m_Src[m_Pos + 1] == '/'))
                            m_Pos++;
                        m_Pos = Math.Min(m_Pos + 2, m_Src.Length);
                        continue;
                    }
                }
                break;
            }
        }

        PbxNode ParseValue()
        {
            SkipWhitespaceAndComments();
            if (m_Pos >= m_Src.Length)
                throw new FormatException("Unexpected end of pbxproj input.");
            char c = m_Src[m_Pos];
            if (c == '{') return ParseDict();
            if (c == '(') return ParseArray();
            return new PbxString(ParseString());
        }

        PbxDict ParseDict()
        {
            SkipWhitespaceAndComments();
            if (m_Pos >= m_Src.Length || m_Src[m_Pos] != '{')
                throw new FormatException($"Expected '{{' at position {m_Pos} in pbxproj.");
            m_Pos++;
            var dict = new PbxDict();
            while (true)
            {
                SkipWhitespaceAndComments();
                if (m_Pos >= m_Src.Length)
                    throw new FormatException("Unterminated dictionary in pbxproj.");
                if (m_Src[m_Pos] == '}')
                {
                    m_Pos++;
                    return dict;
                }
                string key = ParseString();
                SkipWhitespaceAndComments();
                if (m_Pos >= m_Src.Length || m_Src[m_Pos] != '=')
                    throw new FormatException($"Expected '=' after key '{key}' at position {m_Pos}.");
                m_Pos++;
                var val = ParseValue();
                dict[key] = val;
                SkipWhitespaceAndComments();
                if (m_Pos < m_Src.Length && m_Src[m_Pos] == ';')
                    m_Pos++;
            }
        }

        PbxArray ParseArray()
        {
            SkipWhitespaceAndComments();
            if (m_Pos >= m_Src.Length || m_Src[m_Pos] != '(')
                throw new FormatException($"Expected '(' at position {m_Pos} in pbxproj.");
            m_Pos++;
            var arr = new PbxArray();
            while (true)
            {
                SkipWhitespaceAndComments();
                if (m_Pos >= m_Src.Length)
                    throw new FormatException("Unterminated array in pbxproj.");
                if (m_Src[m_Pos] == ')')
                {
                    m_Pos++;
                    return arr;
                }
                arr.Values.Add(ParseValue());
                SkipWhitespaceAndComments();
                if (m_Pos < m_Src.Length && m_Src[m_Pos] == ',')
                    m_Pos++;
            }
        }

        string ParseString()
        {
            SkipWhitespaceAndComments();
            if (m_Pos >= m_Src.Length)
                throw new FormatException("Unexpected end of pbxproj while reading string.");
            if (m_Src[m_Pos] == '"')
            {
                m_Pos++;
                var sb = new StringBuilder();
                while (m_Pos < m_Src.Length)
                {
                    char c = m_Src[m_Pos++];
                    if (c == '"')
                        return sb.ToString();
                    if (c == '\\' && m_Pos < m_Src.Length)
                    {
                        char esc = m_Src[m_Pos++];
                        switch (esc)
                        {
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            default: sb.Append(esc); break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                throw new FormatException("Unterminated quoted string in pbxproj.");
            }

            int start = m_Pos;
            while (m_Pos < m_Src.Length)
            {
                char c = m_Src[m_Pos];
                if (char.IsWhiteSpace(c) || c == ';' || c == ',' || c == '=' || c == '(' || c == ')' || c == '{' || c == '}')
                    break;
                if (c == '/' && m_Pos + 1 < m_Src.Length && (m_Src[m_Pos + 1] == '/' || m_Src[m_Pos + 1] == '*'))
                    break;
                m_Pos++;
            }
            if (m_Pos == start)
                throw new FormatException($"Unexpected character '{m_Src[m_Pos]}' at position {m_Pos} in pbxproj.");
            return m_Src.Substring(start, m_Pos - start);
        }
    }

    internal static class PbxWriter
    {
        static readonly string[] s_SectionOrder =
        {
            "PBXBuildFile",
            "PBXContainerItemProxy",
            "PBXCopyFilesBuildPhase",
            "PBXFileReference",
            "PBXFrameworksBuildPhase",
            "PBXGroup",
            "PBXHeadersBuildPhase",
            "PBXNativeTarget",
            "PBXProject",
            "PBXReferenceProxy",
            "PBXResourcesBuildPhase",
            "PBXShellScriptBuildPhase",
            "PBXSourcesBuildPhase",
            "PBXTargetDependency",
            "PBXVariantGroup",
            "XCBuildConfiguration",
            "XCConfigurationList",
            "XCRemoteSwiftPackageReference",
            "XCSwiftPackageProductDependency",
        };

        public static string Write(PbxDict root)
        {
            var sb = new StringBuilder();
            sb.Append("// !$*UTF8*$!\n{\n");
            foreach (var key in root.KeyOrder)
            {
                if (key == "objects" && root[key] is PbxDict objects)
                {
                    sb.Append("\tobjects = {\n");
                    WriteObjectsSectioned(sb, objects);
                    sb.Append("\t};\n");
                }
                else
                {
                    sb.Append('\t').Append(Quote(key)).Append(" = ");
                    WriteNode(sb, root[key], 1, inline: false);
                    sb.Append(";\n");
                }
            }
            sb.Append("}\n");
            return sb.ToString();
        }

        static void WriteObjectsSectioned(StringBuilder sb, PbxDict objects)
        {
            var byIsa = new Dictionary<string, List<(string Guid, PbxDict Obj)>>(StringComparer.Ordinal);
            var unknownIsas = new List<string>();

            foreach (var guid in objects.KeyOrder)
            {
                if (objects[guid] is not PbxDict obj) continue;
                string isa = obj.GetString("isa") ?? "Unknown";
                if (!byIsa.TryGetValue(isa, out var list))
                {
                    list = new List<(string, PbxDict)>();
                    byIsa[isa] = list;
                    if (Array.IndexOf(s_SectionOrder, isa) < 0)
                        unknownIsas.Add(isa);
                }
                list.Add((guid, obj));
            }

            var orderedIsas = new List<string>(s_SectionOrder.Length + unknownIsas.Count);
            orderedIsas.AddRange(s_SectionOrder);
            unknownIsas.Sort(StringComparer.Ordinal);
            orderedIsas.AddRange(unknownIsas);

            foreach (var isa in orderedIsas)
            {
                if (!byIsa.TryGetValue(isa, out var items) || items.Count == 0)
                    continue;
                bool compact = isa == "PBXBuildFile" || isa == "PBXFileReference";
                sb.Append('\n');
                sb.Append("/* Begin ").Append(isa).Append(" section */\n");
                foreach (var (guid, obj) in items)
                {
                    sb.Append("\t\t").Append(Quote(guid)).Append(" = ");
                    WriteNode(sb, obj, 2, inline: compact);
                    sb.Append(";\n");
                }
                sb.Append("/* End ").Append(isa).Append(" section */\n");
            }
        }

        static void WriteNode(StringBuilder sb, PbxNode node, int indent, bool inline)
        {
            if (node is PbxString ps)
            {
                sb.Append(Quote(ps.Value));
            }
            else if (node is PbxDict dict)
            {
                if (inline)
                {
                    sb.Append('{');
                    foreach (var key in dict.KeyOrder)
                    {
                        sb.Append(Quote(key)).Append(" = ");
                        WriteNode(sb, dict[key], indent + 1, inline: true);
                        sb.Append("; ");
                    }
                    sb.Append('}');
                }
                else
                {
                    sb.Append("{\n");
                    foreach (var key in dict.KeyOrder)
                    {
                        AppendTabs(sb, indent + 1);
                        sb.Append(Quote(key)).Append(" = ");
                        WriteNode(sb, dict[key], indent + 1, inline: false);
                        sb.Append(";\n");
                    }
                    AppendTabs(sb, indent);
                    sb.Append('}');
                }
            }
            else if (node is PbxArray arr)
            {
                if (inline)
                {
                    sb.Append('(');
                    for (int i = 0; i < arr.Values.Count; i++)
                    {
                        WriteNode(sb, arr.Values[i], indent + 1, inline: true);
                        sb.Append(", ");
                    }
                    sb.Append(')');
                }
                else
                {
                    sb.Append("(\n");
                    for (int i = 0; i < arr.Values.Count; i++)
                    {
                        AppendTabs(sb, indent + 1);
                        WriteNode(sb, arr.Values[i], indent + 1, inline: false);
                        sb.Append(",\n");
                    }
                    AppendTabs(sb, indent);
                    sb.Append(')');
                }
            }
        }

        static void AppendTabs(StringBuilder sb, int count)
        {
            for (int i = 0; i < count; i++)
                sb.Append('\t');
        }

        public static string Quote(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "\"\"";
            bool safe = true;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                    || c == '_' || c == '.' || c == '/' || c == '$';
                if (!ok)
                {
                    safe = false;
                    break;
                }
            }
            if (safe)
                return s;

            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }

    public partial class PBXProject
    {
        [Unbound.EditorFaithful("matches the Unity 6000.0.71f1 Editor, tests/projects/defaultstate")]
        public string unityPostprocessTargetPhonyBuildPhaseName => "Unity Phony Postprocess Target";

        PbxDict m_Root;
        string m_UnityMainTargetGuid;
        string m_UnityFrameworkTargetGuid;
        string m_UnityTestTargetGuid;
        readonly PBX.PBXProjectSection m_ProjectSection = new PBX.PBXProjectSection();

        // Internal projection matching UnityEditor.iOS.Xcode.PBXProject.project when
        // postprocessors reflect on PBXProject.project.project.entitlementsFile.
        internal PBX.PBXProjectSection project => m_ProjectSection;

        static readonly Dictionary<string, (string FileType, string Phase)> s_ExtensionInfo =
            new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
            {
                { ".a", ("archive.ar", "PBXFrameworksBuildPhase") },
                { ".app", ("wrapper.application", null) },
                { ".appex", ("wrapper.app-extension", null) },
                { ".bin", ("archive.macbinary", "PBXResourcesBuildPhase") },
                { ".s", ("sourcecode.asm", "PBXSourcesBuildPhase") },
                { ".c", ("sourcecode.c.c", "PBXSourcesBuildPhase") },
                { ".cc", ("sourcecode.cpp.cpp", "PBXSourcesBuildPhase") },
                { ".cpp", ("sourcecode.cpp.cpp", "PBXSourcesBuildPhase") },
                { ".swift", ("sourcecode.swift", "PBXSourcesBuildPhase") },
                { ".dll", ("file", "PBXResourcesBuildPhase") },
                { ".framework", ("wrapper.framework", "PBXFrameworksBuildPhase") },
                { ".xcframework", ("wrapper.xcframework", "PBXFrameworksBuildPhase") },
                { ".h", ("sourcecode.c.h", "PBXHeadersBuildPhase") },
                { ".hpp", ("sourcecode.cpp.h", "PBXHeadersBuildPhase") },
                { ".pch", ("sourcecode.c.h", "PBXHeadersBuildPhase") },
                { ".icns", ("image.icns", "PBXResourcesBuildPhase") },
                { ".xcassets", ("folder.assetcatalog", "PBXResourcesBuildPhase") },
                { ".inc", ("sourcecode.inc", null) },
                { ".m", ("sourcecode.c.objc", "PBXSourcesBuildPhase") },
                { ".mm", ("sourcecode.cpp.objcpp", "PBXSourcesBuildPhase") },
                { ".nib", ("wrapper.nib", "PBXResourcesBuildPhase") },
                { ".plist", ("text.plist.xml", "PBXResourcesBuildPhase") },
                { ".png", ("image.png", "PBXResourcesBuildPhase") },
                { ".rtf", ("text.rtf", "PBXResourcesBuildPhase") },
                { ".tiff", ("image.tiff", "PBXResourcesBuildPhase") },
                { ".txt", ("text", "PBXResourcesBuildPhase") },
                { ".json", ("text.json", "PBXResourcesBuildPhase") },
                { ".xcodeproj", ("wrapper.pb-project", null) },
                { ".xib", ("file.xib", "PBXResourcesBuildPhase") },
                { ".strings", ("text.plist.strings", "PBXResourcesBuildPhase") },
                { ".storyboard", ("file.storyboard", "PBXResourcesBuildPhase") },
                { ".bundle", ("wrapper.plug-in", "PBXResourcesBuildPhase") },
                { ".dylib", ("compiled.mach-o.dylib", "PBXFrameworksBuildPhase") },
                { ".tbd", ("sourcecode.text-based-dylib-definition", "PBXFrameworksBuildPhase") },
                { ".entitlements", ("text.plist.entitlements", null) },
                { ".modulemap", ("sourcecode.module-map", null) },
                { ".metal", ("sourcecode.metal", "PBXSourcesBuildPhase") },
                { ".metallib", ("file", "PBXResourcesBuildPhase") },
            };

        public PBXProject()
        {
            InitEmpty();
        }

        void InitEmpty()
        {
            m_Root = new PbxDict();
            m_Root.SetString("archiveVersion", "1");
            m_Root["classes"] = new PbxDict();
            m_Root.SetString("objectVersion", "56");
            m_Root["objects"] = new PbxDict();
            m_Root.SetString("rootObject", string.Empty);
        }

        PbxDict Objects => m_Root.GetOrCreateDict("objects");

        public static string GetPBXProjectPath(string buildPath)
        {
            return Path.Combine(buildPath ?? string.Empty, "Unity-iPhone.xcodeproj/project.pbxproj");
        }

        [Obsolete("This function is deprecated. There are two targets now, call GetUnityMainTargetGuid() - for app or GetUnityFrameworkTargetGuid() - for source/plugins to get Guid instead of calling to TargetGuidByName(GetUnityTargetName()).", true)]
        [Unbound.EditorFaithful("UnityEditor.iOS.Xcode.PBXProject returns the constant legacy target name Unity-iPhone")]
        public static string GetUnityTargetName() => "Unity-iPhone";

        [Unbound.EditorFaithful("UnityEditor.iOS.Xcode.PBXProject returns the constant test target name Unity-iPhone Tests")]
        public static string GetUnityTestTargetName() => "Unity-iPhone Tests";

        public static bool IsKnownExtension(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            if (!ext.StartsWith(".", StringComparison.Ordinal)) ext = "." + ext;
            return s_ExtensionInfo.ContainsKey(ext);
        }

        public static bool IsBuildable(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            if (!ext.StartsWith(".", StringComparison.Ordinal)) ext = "." + ext;
            return s_ExtensionInfo.TryGetValue(ext, out var info) && info.Phase != null;
        }

        public void ReadFromFile(string path) => ReadFromString(File.ReadAllText(path));

        public void ReadFromStream(TextReader sr) => ReadFromString(sr.ReadToEnd());

        public void ReadFromString(string src)
        {
            m_Root = PbxParser.Parse(src);
            m_UnityMainTargetGuid = null;
            m_UnityFrameworkTargetGuid = null;
            m_UnityTestTargetGuid = null;
            m_ProjectSection.project.entitlementsFile =
                GetBuildPropertyForAnyConfig(GetUnityMainTargetGuid(), "CODE_SIGN_ENTITLEMENTS");
        }

        public void WriteToFile(string path)
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            File.WriteAllText(path, WriteToString(), utf8NoBom);
        }

        public void WriteToStream(TextWriter sw) => sw.Write(WriteToString());

        public string WriteToString() => PbxWriter.Write(m_Root);

        public string ProjectGuid() => m_Root.GetString("rootObject");

        public string TargetGuidByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var objs = Objects;
            foreach (var guid in objs.KeyOrder)
            {
                if (objs[guid] is PbxDict obj && obj.GetString("isa") == "PBXNativeTarget" && obj.GetString("name") == name)
                    return guid;
            }
            return null;
        }

        public string GetUnityMainTargetGuid()
        {
            if (!string.IsNullOrEmpty(m_UnityMainTargetGuid))
                return m_UnityMainTargetGuid;
            m_UnityMainTargetGuid = TargetGuidByName("Unity-iPhone");
            if (string.IsNullOrEmpty(m_UnityMainTargetGuid))
            {
                var proj = Objects.GetDict(ProjectGuid());
                var targets = proj?.GetArray("targets");
                if (targets != null && targets.Values.Count > 0 && targets.Values[0] is PbxString ps)
                    m_UnityMainTargetGuid = ps.Value;
            }
            return m_UnityMainTargetGuid;
        }

        public string GetUnityFrameworkTargetGuid()
        {
            if (!string.IsNullOrEmpty(m_UnityFrameworkTargetGuid))
                return m_UnityFrameworkTargetGuid;
            // When the Xcode project has a dedicated UnityFramework target, use it; on single-target
            // projects fall back to Unity-iPhone so SDK post-process scripts targeting
            // GetUnityFrameworkTargetGuid() still wire frameworks and build flags into the app.
            m_UnityFrameworkTargetGuid = TargetGuidByName("UnityFramework") ?? GetUnityMainTargetGuid();
            return m_UnityFrameworkTargetGuid;
        }

        public string GetUnityMainTestTargetGuid()
        {
            if (!string.IsNullOrEmpty(m_UnityTestTargetGuid))
                return m_UnityTestTargetGuid;
            m_UnityTestTargetGuid = TargetGuidByName(GetUnityTestTargetName());
            return m_UnityTestTargetGuid;
        }

        protected void SetUnityMainTargetGuid(string guid) => m_UnityMainTargetGuid = guid;
        protected void SetUnityFrameworkTargetGuid(string guid) => m_UnityFrameworkTargetGuid = guid;
        protected void SetUnityMainTestTargetGuid(string guid) => m_UnityTestTargetGuid = guid;

        string GenerateGuid(string seed)
        {
            var objs = Objects;
            for (int attempt = 0; attempt < 64; attempt++)
            {
                var input = attempt == 0 ? seed : $"{seed}#{attempt}";
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder(24);
                for (int i = 0; i < 12; i++)
                    sb.Append(hash[i].ToString("X2"));
                string candidate = sb.ToString();
                if (!objs.ContainsKey(candidate))
                    return candidate;
            }
            return Guid.NewGuid().ToString("N").Substring(0, 24).ToUpperInvariant();
        }

        static string SourceTreeToString(PBXSourceTree tree) => tree switch
        {
            PBXSourceTree.Absolute => "<absolute>",
            PBXSourceTree.Source => "SOURCE_ROOT",
            PBXSourceTree.Group => "<group>",
            PBXSourceTree.Build => "BUILT_PRODUCTS_DIR",
            PBXSourceTree.Developer => "DEVELOPER_DIR",
            PBXSourceTree.Sdk => "SDKROOT",
            _ => "SOURCE_ROOT",
        };

        static PBXSourceTree ParseSourceTree(string s) => s switch
        {
            "<absolute>" => PBXSourceTree.Absolute,
            "SOURCE_ROOT" => PBXSourceTree.Source,
            "<group>" => PBXSourceTree.Group,
            "BUILT_PRODUCTS_DIR" => PBXSourceTree.Build,
            "DEVELOPER_DIR" => PBXSourceTree.Developer,
            "SDKROOT" => PBXSourceTree.Sdk,
            _ => PBXSourceTree.Group,
        };

        static string NormalizeSlash(string path) => (path ?? string.Empty).Replace('\\', '/').TrimStart('/');

        PbxDict GetMainGroup(out string mainGroupGuid)
        {
            var proj = Objects.GetDict(ProjectGuid());
            mainGroupGuid = proj?.GetString("mainGroup");
            return string.IsNullOrEmpty(mainGroupGuid) ? null : Objects.GetDict(mainGroupGuid);
        }

        PbxDict EnsureGroupByPath(string groupPath)
        {
            var group = GetMainGroup(out _);
            if (group == null) return null;
            string clean = NormalizeSlash(groupPath);
            if (string.IsNullOrEmpty(clean)) return group;

            var parts = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string accum = string.Empty;
            foreach (var part in parts)
            {
                accum = string.IsNullOrEmpty(accum) ? part : accum + "/" + part;
                var children = group.GetOrCreateArray("children");
                PbxDict found = null;
                foreach (var childNode in children.Values)
                {
                    if (childNode is not PbxString childGuid) continue;
                    var childObj = Objects.GetDict(childGuid.Value);
                    if (childObj != null && childObj.GetString("isa") == "PBXGroup" &&
                        (childObj.GetString("name") == part || childObj.GetString("path") == part))
                    {
                        found = childObj;
                        break;
                    }
                }
                if (found == null)
                {
                    string newGuid = GenerateGuid($"PBXGroup:{accum}");
                    found = new PbxDict();
                    found.SetString("isa", "PBXGroup");
                    found["children"] = new PbxArray();
                    found.SetString("name", part);
                    found.SetString("sourceTree", "<group>");
                    Objects[newGuid] = found;
                    children.AddUniqueString(newGuid);
                }
                group = found;
            }
            return group;
        }

        public string AddFile(string path, string projectPath, PBXSourceTree sourceTree = PBXSourceTree.Source)
        {
            string normPath = (path ?? string.Empty).Replace('\\', '/');
            string normProjPath = NormalizeSlash(string.IsNullOrEmpty(projectPath) ? normPath : projectPath);
            string existing = FindFileGuidByProjectPath(normProjPath) ?? FindFileGuidByRealPath(normPath, sourceTree);
            if (!string.IsNullOrEmpty(existing))
                return existing;

            string ext = Path.GetExtension(normPath);
            string fileType = s_ExtensionInfo.TryGetValue(ext, out var info) ? info.FileType : "file";
            string fileName = Path.GetFileName(normProjPath);
            string groupPath = Path.GetDirectoryName(normProjPath)?.Replace('\\', '/') ?? string.Empty;

            string guid = GenerateGuid($"PBXFileReference:{sourceTree}:{normPath}:{normProjPath}");
            var fref = new PbxDict();
            fref.SetString("isa", "PBXFileReference");
            fref.SetString("lastKnownFileType", fileType);
            if (!string.IsNullOrEmpty(fileName) && fileName != normPath)
                fref.SetString("name", fileName);
            fref.SetString("path", normPath);
            fref.SetString("sourceTree", SourceTreeToString(sourceTree));
            Objects[guid] = fref;

            var parentGroup = EnsureGroupByPath(groupPath);
            parentGroup?.GetOrCreateArray("children").AddUniqueString(guid);
            return guid;
        }

        public string AddFolderReference(string path, string projectPath, PBXSourceTree sourceTree = PBXSourceTree.Source)
        {
            string normPath = (path ?? string.Empty).Replace('\\', '/');
            string normProjPath = NormalizeSlash(string.IsNullOrEmpty(projectPath) ? normPath : projectPath);
            string existing = FindFileGuidByProjectPath(normProjPath) ?? FindFileGuidByRealPath(normPath, sourceTree);
            if (!string.IsNullOrEmpty(existing))
                return existing;

            string fileName = Path.GetFileName(normProjPath);
            string groupPath = Path.GetDirectoryName(normProjPath)?.Replace('\\', '/') ?? string.Empty;

            string guid = GenerateGuid($"PBXFileReference:Folder:{sourceTree}:{normPath}:{normProjPath}");
            var fref = new PbxDict();
            fref.SetString("isa", "PBXFileReference");
            fref.SetString("lastKnownFileType", "folder");
            if (!string.IsNullOrEmpty(fileName) && fileName != normPath)
                fref.SetString("name", fileName);
            fref.SetString("path", normPath);
            fref.SetString("sourceTree", SourceTreeToString(sourceTree));
            Objects[guid] = fref;

            var parentGroup = EnsureGroupByPath(groupPath);
            parentGroup?.GetOrCreateArray("children").AddUniqueString(guid);
            return guid;
        }

        string FindOrCreateBuildPhase(string targetGuid, string phaseIsa, bool createIfMissing)
        {
            var target = Objects.GetDict(targetGuid);
            if (target == null) return null;
            var phases = target.GetOrCreateArray("buildPhases");
            foreach (var node in phases.Values)
            {
                if (node is not PbxString phaseGuid) continue;
                var phaseObj = Objects.GetDict(phaseGuid.Value);
                if (phaseObj != null && phaseObj.GetString("isa") == phaseIsa)
                    return phaseGuid.Value;
            }
            if (!createIfMissing) return null;

            string newGuid = GenerateGuid($"{phaseIsa}:{targetGuid}");
            var created = new PbxDict();
            created.SetString("isa", phaseIsa);
            created.SetString("buildActionMask", "2147483647");
            created["files"] = new PbxArray();
            created.SetString("runOnlyForDeploymentPostprocessing", "0");
            Objects[newGuid] = created;
            phases.AddUniqueString(newGuid);
            return newGuid;
        }

        public string GetSourcesBuildPhaseByTarget(string targetGuid) => FindOrCreateBuildPhase(targetGuid, "PBXSourcesBuildPhase", false);
        public string AddSourcesBuildPhase(string targetGuid) => FindOrCreateBuildPhase(targetGuid, "PBXSourcesBuildPhase", true);
        public string GetHeadersBuildPhaseByTarget(string targetGuid) => FindOrCreateBuildPhase(targetGuid, "PBXHeadersBuildPhase", false);
        public string AddHeadersBuildPhase(string targetGuid) => FindOrCreateBuildPhase(targetGuid, "PBXHeadersBuildPhase", true);
        public string GetResourcesBuildPhaseByTarget(string targetGuid) => FindOrCreateBuildPhase(targetGuid, "PBXResourcesBuildPhase", false);
        public string AddResourcesBuildPhase(string targetGuid) => FindOrCreateBuildPhase(targetGuid, "PBXResourcesBuildPhase", true);
        public string GetFrameworksBuildPhaseByTarget(string targetGuid) => FindOrCreateBuildPhase(targetGuid, "PBXFrameworksBuildPhase", false);
        public string AddFrameworksBuildPhase(string targetGuid) => FindOrCreateBuildPhase(targetGuid, "PBXFrameworksBuildPhase", true);

        public string[] GetAllBuildPhasesForTarget(string targetGuid)
        {
            var target = Objects.GetDict(targetGuid);
            var phases = target?.GetArray("buildPhases");
            return phases == null ? Array.Empty<string>() : phases.ToStringList().ToArray();
        }

        public string GetCopyFilesBuildPhaseByTarget(string targetGuid, string name, string dstPath, string subfolderSpec)
        {
            var target = Objects.GetDict(targetGuid);
            var phases = target?.GetArray("buildPhases");
            if (phases == null) return null;
            foreach (var node in phases.Values)
            {
                if (node is not PbxString phaseGuid) continue;
                var obj = Objects.GetDict(phaseGuid.Value);
                if (obj == null || obj.GetString("isa") != "PBXCopyFilesBuildPhase") continue;
                if (obj.GetString("name") == name &&
                    obj.GetString("dstPath") == (dstPath ?? string.Empty) &&
                    obj.GetString("dstSubfolderSpec") == subfolderSpec)
                    return phaseGuid.Value;
            }
            return null;
        }

        public string AddCopyFilesBuildPhase(string targetGuid, string name, string dstPath, string subfolderSpec)
        {
            string existing = GetCopyFilesBuildPhaseByTarget(targetGuid, name, dstPath, subfolderSpec);
            if (!string.IsNullOrEmpty(existing)) return existing;

            var target = Objects.GetDict(targetGuid);
            if (target == null) return null;

            string guid = GenerateGuid($"PBXCopyFilesBuildPhase:{targetGuid}:{name}:{dstPath}:{subfolderSpec}");
            var phase = new PbxDict();
            phase.SetString("isa", "PBXCopyFilesBuildPhase");
            phase.SetString("buildActionMask", "2147483647");
            phase.SetString("dstPath", dstPath ?? string.Empty);
            phase.SetString("dstSubfolderSpec", subfolderSpec ?? "10");
            phase["files"] = new PbxArray();
            phase.SetString("name", name ?? "Copy Files");
            phase.SetString("runOnlyForDeploymentPostprocessing", "0");
            Objects[guid] = phase;
            target.GetOrCreateArray("buildPhases").AddUniqueString(guid);
            return guid;
        }

        string ResolvePhaseForFile(string targetGuid, string fileGuid)
        {
            var fref = Objects.GetDict(fileGuid);
            if (fref == null) return GetResourcesBuildPhaseByTarget(targetGuid);
            string ftype = fref.GetString("lastKnownFileType") ?? fref.GetString("explicitFileType") ?? string.Empty;
            if (ftype == "folder")
                return FindOrCreateBuildPhase(targetGuid, "PBXResourcesBuildPhase", true);

            string path = fref.GetString("path") ?? fref.GetString("name") ?? string.Empty;
            string ext = Path.GetExtension(path);
            if (s_ExtensionInfo.TryGetValue(ext, out var info))
                return info.Phase != null ? FindOrCreateBuildPhase(targetGuid, info.Phase, true) : null;

            return FindOrCreateBuildPhase(targetGuid, "PBXResourcesBuildPhase", true);
        }

        public void AddFileToBuild(string targetGuid, string fileGuid)
        {
            if (string.IsNullOrEmpty(targetGuid) || string.IsNullOrEmpty(fileGuid)) return;
            string phaseGuid = ResolvePhaseForFile(targetGuid, fileGuid);
            if (!string.IsNullOrEmpty(phaseGuid))
                AddFileToBuildSectionInternal(targetGuid, phaseGuid, fileGuid, compileFlags: null, weak: false, attributes: null);
        }

        public void AddFileToBuildWithFlags(string targetGuid, string fileGuid, string compileFlags)
        {
            if (string.IsNullOrEmpty(targetGuid) || string.IsNullOrEmpty(fileGuid)) return;
            string phaseGuid = ResolvePhaseForFile(targetGuid, fileGuid);
            if (!string.IsNullOrEmpty(phaseGuid))
                AddFileToBuildSectionInternal(targetGuid, phaseGuid, fileGuid, compileFlags: compileFlags, weak: false, attributes: null);
        }

        internal void AddBuildFileImpl(string targetGuid, string fileGuid, bool weak, string compileFlags)
        {
            if (string.IsNullOrEmpty(targetGuid) || string.IsNullOrEmpty(fileGuid)) return;
            string phaseGuid = ResolvePhaseForFile(targetGuid, fileGuid);
            if (!string.IsNullOrEmpty(phaseGuid))
                AddFileToBuildSectionInternal(targetGuid, phaseGuid, fileGuid, compileFlags: compileFlags, weak: weak, attributes: null);
        }

        public void AddFileToBuildSection(string targetGuid, string sectionGuid, string fileGuid)
        {
            if (string.IsNullOrEmpty(sectionGuid) || string.IsNullOrEmpty(fileGuid)) return;
            AddFileToBuildSectionInternal(targetGuid, sectionGuid, fileGuid, compileFlags: null, weak: false, attributes: null);
        }

        internal void AddFileToBuildSectionInternal(
            string targetGuid,
            string sectionGuid,
            string fileGuid,
            string compileFlags,
            bool weak,
            string[] attributes)
        {
            var phase = Objects.GetDict(sectionGuid);
            if (phase == null) return;
            var files = phase.GetOrCreateArray("files");

            // Avoid duplicate PBXBuildFile for same fileRef in the same build phase.
            foreach (var node in files.Values)
            {
                if (node is not PbxString existingBfGuid) continue;
                var existingBf = Objects.GetDict(existingBfGuid.Value);
                if (existingBf != null && existingBf.GetString("fileRef") == fileGuid)
                {
                    ApplyBuildFileSettings(existingBf, compileFlags, weak, attributes);
                    return;
                }
            }

            string bfGuid = GenerateGuid($"PBXBuildFile:{targetGuid}:{sectionGuid}:{fileGuid}");
            var bf = new PbxDict();
            bf.SetString("isa", "PBXBuildFile");
            bf.SetString("fileRef", fileGuid);
            ApplyBuildFileSettings(bf, compileFlags, weak, attributes);
            Objects[bfGuid] = bf;
            files.AddUniqueString(bfGuid);
        }

        static void ApplyBuildFileSettings(PbxDict bf, string compileFlags, bool weak, string[] attributes)
        {
            if (!string.IsNullOrEmpty(compileFlags))
            {
                var settings = bf.GetOrCreateDict("settings");
                settings.SetString("COMPILER_FLAGS", compileFlags);
            }
            if (weak || (attributes != null && attributes.Length > 0))
            {
                var settings = bf.GetOrCreateDict("settings");
                var attrs = settings.GetOrCreateArray("ATTRIBUTES");
                if (weak) attrs.AddUniqueString("Weak");
                if (attributes != null)
                {
                    foreach (var a in attributes)
                        if (!string.IsNullOrEmpty(a))
                            attrs.AddUniqueString(a);
                }
            }
        }

        public void RemoveFileFromBuild(string targetGuid, string fileGuid)
        {
            var target = Objects.GetDict(targetGuid);
            var phases = target?.GetArray("buildPhases");
            if (phases == null || string.IsNullOrEmpty(fileGuid)) return;

            foreach (var node in phases.Values)
            {
                if (node is not PbxString phaseGuid) continue;
                var phase = Objects.GetDict(phaseGuid.Value);
                var files = phase?.GetArray("files");
                if (files == null) continue;

                for (int i = files.Values.Count - 1; i >= 0; i--)
                {
                    if (files.Values[i] is not PbxString bfGuid) continue;
                    var bf = Objects.GetDict(bfGuid.Value);
                    if (bf != null && bf.GetString("fileRef") == fileGuid)
                    {
                        files.Values.RemoveAt(i);
                        Objects.Remove(bfGuid.Value);
                    }
                }
            }
        }

        public void RemoveFile(string fileGuid)
        {
            if (string.IsNullOrEmpty(fileGuid)) return;
            var objs = Objects;
            foreach (var guid in new List<string>(objs.KeyOrder))
            {
                var obj = objs.GetDict(guid);
                if (obj == null) continue;
                string isa = obj.GetString("isa");
                if (isa == "PBXNativeTarget")
                    RemoveFileFromBuild(guid, fileGuid);
                else if (isa == "PBXGroup")
                    obj.GetArray("children")?.RemoveString(fileGuid);
            }
            objs.Remove(fileGuid);
        }

        public string FindFileGuidByRealPath(string path, PBXSourceTree sourceTree)
        {
            string norm = (path ?? string.Empty).Replace('\\', '/');
            string treeStr = SourceTreeToString(sourceTree);
            var objs = Objects;
            foreach (var guid in objs.KeyOrder)
            {
                var obj = objs.GetDict(guid);
                if (obj == null || obj.GetString("isa") != "PBXFileReference") continue;
                if (obj.GetString("path") == norm && obj.GetString("sourceTree") == treeStr)
                    return guid;
            }
            return null;
        }

        public string FindFileGuidByRealPath(string path)
        {
            string norm = (path ?? string.Empty).Replace('\\', '/');
            var objs = Objects;
            foreach (var guid in objs.KeyOrder)
            {
                var obj = objs.GetDict(guid);
                if (obj == null || obj.GetString("isa") != "PBXFileReference") continue;
                if (obj.GetString("path") == norm)
                    return guid;
            }
            return null;
        }

        public string FindFileGuidByProjectPath(string path)
        {
            string norm = NormalizeSlash(path);
            if (string.IsNullOrEmpty(norm)) return null;
            string byReal = FindFileGuidByRealPath(norm);
            if (!string.IsNullOrEmpty(byReal)) return byReal;

            string fileName = Path.GetFileName(norm);
            var objs = Objects;
            foreach (var guid in objs.KeyOrder)
            {
                var obj = objs.GetDict(guid);
                if (obj == null || obj.GetString("isa") != "PBXFileReference") continue;
                string p = obj.GetString("path") ?? string.Empty;
                string n = obj.GetString("name") ?? string.Empty;
                if (p == norm || n == norm || (norm == fileName && (p == fileName || n == fileName)))
                    return guid;
            }
            return null;
        }

        public bool ContainsFileByRealPath(string path) => !string.IsNullOrEmpty(FindFileGuidByRealPath(path));
        public bool ContainsFileByRealPath(string path, PBXSourceTree sourceTree) => !string.IsNullOrEmpty(FindFileGuidByRealPath(path, sourceTree));
        public bool ContainsFileByProjectPath(string path) => !string.IsNullOrEmpty(FindFileGuidByProjectPath(path));

        static string NormalizeFrameworkName(string framework)
        {
            if (string.IsNullOrWhiteSpace(framework)) return string.Empty;
            string trimmed = framework.Trim();
            if (!trimmed.EndsWith(".framework", StringComparison.OrdinalIgnoreCase) &&
                !trimmed.EndsWith(".tbd", StringComparison.OrdinalIgnoreCase) &&
                !trimmed.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
                trimmed += ".framework";
            return trimmed;
        }

        static string SystemFrameworkPath(string framework)
        {
            if (framework.EndsWith(".tbd", StringComparison.OrdinalIgnoreCase) ||
                framework.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
                return "usr/lib/" + framework;
            return "System/Library/Frameworks/" + framework;
        }

        public bool ContainsFramework(string targetGuid, string framework)
        {
            string fwName = NormalizeFrameworkName(framework);
            string phaseGuid = GetFrameworksBuildPhaseByTarget(targetGuid);
            var phase = string.IsNullOrEmpty(phaseGuid) ? null : Objects.GetDict(phaseGuid);
            var files = phase?.GetArray("files");
            if (files == null) return false;
            foreach (var node in files.Values)
            {
                if (node is not PbxString bfGuid) continue;
                var bf = Objects.GetDict(bfGuid.Value);
                string frefGuid = bf?.GetString("fileRef");
                var fref = string.IsNullOrEmpty(frefGuid) ? null : Objects.GetDict(frefGuid);
                if (fref == null) continue;
                string name = fref.GetString("name") ?? Path.GetFileName(fref.GetString("path") ?? string.Empty);
                if (string.Equals(name, fwName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public void AddFrameworkToProject(string targetGuid, string framework, bool weak)
        {
            if (string.IsNullOrEmpty(targetGuid) || string.IsNullOrWhiteSpace(framework)) return;
            string fwName = NormalizeFrameworkName(framework);
            string fwPath = SystemFrameworkPath(fwName);
            string frefGuid = FindFileGuidByRealPath(fwPath, PBXSourceTree.Sdk);
            if (string.IsNullOrEmpty(frefGuid))
            {
                frefGuid = GenerateGuid($"PBXFileReference:SysFramework:{fwName}");
                var fref = new PbxDict();
                fref.SetString("isa", "PBXFileReference");
                string ext = Path.GetExtension(fwName);
                string ftype = s_ExtensionInfo.TryGetValue(ext, out var info) ? info.FileType : "wrapper.framework";
                fref.SetString("lastKnownFileType", ftype);
                fref.SetString("name", fwName);
                fref.SetString("path", fwPath);
                fref.SetString("sourceTree", "SDKROOT");
                Objects[frefGuid] = fref;
                EnsureGroupByPath("Frameworks")?.GetOrCreateArray("children").AddUniqueString(frefGuid);
            }

            string phaseGuid = FindOrCreateBuildPhase(targetGuid, "PBXFrameworksBuildPhase", true);
            AddFileToBuildSectionInternal(targetGuid, phaseGuid, frefGuid, compileFlags: null, weak: weak, attributes: null);
        }

        public void RemoveFrameworkFromProject(string targetGuid, string framework)
        {
            if (string.IsNullOrEmpty(targetGuid) || string.IsNullOrWhiteSpace(framework)) return;
            string fwName = NormalizeFrameworkName(framework);
            string phaseGuid = GetFrameworksBuildPhaseByTarget(targetGuid);
            var phase = string.IsNullOrEmpty(phaseGuid) ? null : Objects.GetDict(phaseGuid);
            var files = phase?.GetArray("files");
            if (files == null) return;

            for (int i = files.Values.Count - 1; i >= 0; i--)
            {
                if (files.Values[i] is not PbxString bfGuid) continue;
                var bf = Objects.GetDict(bfGuid.Value);
                string frefGuid = bf?.GetString("fileRef");
                var fref = string.IsNullOrEmpty(frefGuid) ? null : Objects.GetDict(frefGuid);
                if (fref == null) continue;
                string name = fref.GetString("name") ?? Path.GetFileName(fref.GetString("path") ?? string.Empty);
                if (string.Equals(name, fwName, StringComparison.OrdinalIgnoreCase))
                {
                    files.Values.RemoveAt(i);
                    Objects.Remove(bfGuid.Value);
                }
            }
        }

        List<string> GetConfigGuidsForTarget(string targetGuid)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(targetGuid)) return result;
            var obj = Objects.GetDict(targetGuid);
            string cfgListGuid = obj?.GetString("buildConfigurationList");
            if (string.IsNullOrEmpty(cfgListGuid)) return result;
            var cfgList = Objects.GetDict(cfgListGuid);
            var cfgs = cfgList?.GetArray("buildConfigurations");
            if (cfgs == null) return result;
            foreach (var node in cfgs.Values)
                if (node is PbxString ps)
                    result.Add(ps.Value);
            return result;
        }

        public string BuildConfigByName(string targetGuid, string name)
        {
            foreach (var cfgGuid in GetConfigGuidsForTarget(targetGuid))
            {
                var cfg = Objects.GetDict(cfgGuid);
                if (cfg != null && cfg.GetString("name") == name)
                    return cfgGuid;
            }
            return null;
        }

        public IEnumerable<string> BuildConfigNames()
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cfgGuid in GetConfigGuidsForTarget(ProjectGuid()))
            {
                var name = Objects.GetDict(cfgGuid)?.GetString("name");
                if (!string.IsNullOrEmpty(name) && seen.Add(name))
                    names.Add(name);
            }
            return names;
        }

        public void SetBuildProperty(string targetGuid, string name, string value)
        {
            foreach (var cfgGuid in GetConfigGuidsForTarget(targetGuid))
                SetBuildPropertyForConfig(cfgGuid, name, value);
        }

        public void SetBuildProperty(IEnumerable<string> targetGuids, string name, string value)
        {
            if (targetGuids == null) return;
            foreach (var t in targetGuids)
                SetBuildProperty(t, name, value);
        }

        public void SetBuildPropertyForConfig(string configGuid, string name, string value)
        {
            var cfg = Objects.GetDict(configGuid);
            if (cfg == null || string.IsNullOrEmpty(name)) return;
            var settings = cfg.GetOrCreateDict("buildSettings");
            if (value == null)
                settings.Remove(name);
            else
                settings.SetString(name, value);
            if (string.Equals(name, "CODE_SIGN_ENTITLEMENTS", StringComparison.Ordinal))
                m_ProjectSection.project.entitlementsFile = value;
        }

        public void SetBuildPropertyForConfig(IEnumerable<string> configGuids, string name, string value)
        {
            if (configGuids == null) return;
            foreach (var c in configGuids)
                SetBuildPropertyForConfig(c, name, value);
        }

        public void AddBuildProperty(string targetGuid, string name, string value)
        {
            foreach (var cfgGuid in GetConfigGuidsForTarget(targetGuid))
                AddBuildPropertyForConfig(cfgGuid, name, value);
        }

        public void AddBuildProperty(IEnumerable<string> targetGuids, string name, string value)
        {
            if (targetGuids == null) return;
            foreach (var t in targetGuids)
                AddBuildProperty(t, name, value);
        }

        public void AddBuildPropertyForConfig(string configGuid, string name, string value)
        {
            var cfg = Objects.GetDict(configGuid);
            if (cfg == null || string.IsNullOrEmpty(name) || value == null) return;
            var settings = cfg.GetOrCreateDict("buildSettings");
            var existing = settings[name];
            if (existing == null)
            {
                var created = new PbxArray();
                created.AddUniqueString("$(inherited)");
                created.AddUniqueString(value);
                settings[name] = created;
            }
            else if (existing is PbxArray existingArr)
            {
                existingArr.AddUniqueString(value);
            }
            else if (existing is PbxString ps)
            {
                if (ps.Value == value) return;
                var promoted = new PbxArray();
                promoted.AddUniqueString(ps.Value);
                promoted.AddUniqueString(value);
                settings[name] = promoted;
            }
        }

        public void AddBuildPropertyForConfig(IEnumerable<string> configGuids, string name, string value)
        {
            if (configGuids == null) return;
            foreach (var c in configGuids)
                AddBuildPropertyForConfig(c, name, value);
        }

        public void UpdateBuildProperty(string targetGuid, string name, IEnumerable<string> addValues, IEnumerable<string> removeValues)
        {
            foreach (var cfgGuid in GetConfigGuidsForTarget(targetGuid))
                UpdateBuildPropertyForConfig(cfgGuid, name, addValues, removeValues);
        }

        public void UpdateBuildProperty(IEnumerable<string> targetGuids, string name, IEnumerable<string> addValues, IEnumerable<string> removeValues)
        {
            if (targetGuids == null) return;
            foreach (var t in targetGuids)
                UpdateBuildProperty(t, name, addValues, removeValues);
        }

        public void UpdateBuildPropertyForConfig(string configGuid, string name, IEnumerable<string> addValues, IEnumerable<string> removeValues)
        {
            var cfg = Objects.GetDict(configGuid);
            if (cfg == null || string.IsNullOrEmpty(name)) return;
            var settings = cfg.GetOrCreateDict("buildSettings");

            var list = new List<string>();
            if (settings[name] is PbxArray existingArr)
                list.AddRange(existingArr.ToStringList());
            else if (settings[name] is PbxString existingStr)
                list.Add(existingStr.Value);

            if (removeValues != null)
            {
                foreach (var rv in removeValues)
                    list.RemoveAll(v => v == rv);
            }
            if (addValues != null)
            {
                foreach (var av in addValues)
                    if (av != null && !list.Contains(av))
                        list.Add(av);
            }

            if (list.Count == 0)
            {
                settings.Remove(name);
            }
            else if (list.Count == 1)
            {
                settings.SetString(name, list[0]);
            }
            else
            {
                var arr = new PbxArray();
                foreach (var item in list)
                    arr.Values.Add(new PbxString(item));
                settings[name] = arr;
            }
        }

        public void UpdateBuildPropertyForConfig(IEnumerable<string> configGuids, string name, IEnumerable<string> addValues, IEnumerable<string> removeValues)
        {
            if (configGuids == null) return;
            foreach (var c in configGuids)
                UpdateBuildPropertyForConfig(c, name, addValues, removeValues);
        }

        public string GetBuildPropertyForConfig(string configGuid, string name)
        {
            var cfg = Objects.GetDict(configGuid);
            var settings = cfg?.GetDict("buildSettings");
            if (settings == null || string.IsNullOrEmpty(name)) return null;
            var node = settings[name];
            if (node is PbxString ps) return ps.Value;
            if (node is PbxArray arr) return string.Join(" ", arr.ToStringList());
            return null;
        }

        public string GetBuildPropertyForAnyConfig(string targetGuid, string name)
        {
            foreach (var cfgGuid in GetConfigGuidsForTarget(targetGuid))
            {
                string val = GetBuildPropertyForConfig(cfgGuid, name);
                if (val != null) return val;
            }
            return null;
        }

        public string GetBuildPropertyForAnyConfig(IEnumerable<string> targetGuids, string name)
        {
            if (targetGuids == null) return null;
            foreach (var t in targetGuids)
            {
                string val = GetBuildPropertyForAnyConfig(t, name);
                if (val != null) return val;
            }
            return null;
        }

        public void SetTeamId(string targetGuid, string teamId)
        {
            if (string.IsNullOrEmpty(targetGuid) || string.IsNullOrEmpty(teamId)) return;
            SetBuildProperty(targetGuid, "DEVELOPMENT_TEAM", teamId);
            var proj = Objects.GetDict(ProjectGuid());
            if (proj == null) return;
            var attrs = proj.GetOrCreateDict("attributes");
            var targetAttrs = attrs.GetOrCreateDict("TargetAttributes");
            var perTarget = targetAttrs.GetOrCreateDict(targetGuid);
            perTarget.SetString("DevelopmentTeam", teamId);
        }

        public bool AddCapability(string targetGuid, PBXCapabilityType capability, string entitlementsFilePath = null, bool addOptionalFramework = false)
        {
            if (string.IsNullOrEmpty(targetGuid) || capability == null) return false;
            if (capability.requiresEntitlements && !string.IsNullOrEmpty(entitlementsFilePath))
            {
                SetBuildProperty(targetGuid, "CODE_SIGN_ENTITLEMENTS", entitlementsFilePath);
                m_ProjectSection.project.entitlementsFile = entitlementsFilePath;
                if (!ContainsFileByProjectPath(entitlementsFilePath))
                    AddFile(entitlementsFilePath, entitlementsFilePath, PBXSourceTree.Source);
            }
            if (capability.frameworks != null)
            {
                foreach (var fw in capability.frameworks)
                {
                    if (!string.IsNullOrEmpty(fw) && (!capability.optionalFramework || addOptionalFramework))
                        AddFrameworkToProject(targetGuid, fw, capability.optionalFramework);
                }
            }
            return true;
        }

        public string GetEntitlementFilePathForTarget(string targetGuid)
        {
            return GetBuildPropertyForAnyConfig(targetGuid, "CODE_SIGN_ENTITLEMENTS")
                ?? m_ProjectSection.project.entitlementsFile;
        }

        public string AddShellScriptBuildPhase(string targetGuid, string name, string shellPath, string shellScript)
        {
            return AddShellScriptBuildPhase(targetGuid, name, shellPath, shellScript, null);
        }

        public string AddShellScriptBuildPhase(string targetGuid, string name, string shellPath, string shellScript, List<string> inputPaths)
        {
            var target = Objects.GetDict(targetGuid);
            if (target == null) return null;
            string guid = GenerateGuid($"PBXShellScriptBuildPhase:{targetGuid}:{name}:{shellScript}");
            var phase = new PbxDict();
            phase.SetString("isa", "PBXShellScriptBuildPhase");
            phase.SetString("buildActionMask", "2147483647");
            phase["files"] = new PbxArray();
            var inputs = new PbxArray();
            if (inputPaths != null)
            {
                foreach (var p in inputPaths)
                    if (!string.IsNullOrEmpty(p))
                        inputs.Values.Add(new PbxString(p));
            }
            phase["inputPaths"] = inputs;
            phase.SetString("name", name ?? "Run Script");
            phase["outputPaths"] = new PbxArray();
            phase.SetString("runOnlyForDeploymentPostprocessing", "0");
            phase.SetString("shellPath", string.IsNullOrEmpty(shellPath) ? "/bin/sh" : shellPath);
            phase.SetString("shellScript", shellScript ?? string.Empty);
            Objects[guid] = phase;
            target.GetOrCreateArray("buildPhases").AddUniqueString(guid);
            return guid;
        }
    }
}

namespace UnityEditor.iOS.Xcode.Extensions
{
    public static partial class PBXProjectExtensions
    {
        public static void AddFileToEmbedFrameworks(this PBXProject proj, string targetGuid, string fileGuid, string linkToTargetGuid = null)
        {
            if (proj == null || string.IsNullOrEmpty(targetGuid) || string.IsNullOrEmpty(fileGuid))
                return;
            string embedPhase = proj.GetCopyFilesBuildPhaseByTarget(targetGuid, "Embed Frameworks", "", "10")
                ?? proj.AddCopyFilesBuildPhase(targetGuid, "Embed Frameworks", "", "10");
            if (!string.IsNullOrEmpty(embedPhase))
            {
                proj.AddFileToBuildSectionInternal(
                    targetGuid,
                    embedPhase,
                    fileGuid,
                    compileFlags: null,
                    weak: false,
                    attributes: new[] { "CodeSignOnCopy", "RemoveHeadersOnCopy" });
            }
            if (!string.IsNullOrEmpty(linkToTargetGuid))
                proj.AddFileToBuild(linkToTargetGuid, fileGuid);
        }
    }
}

namespace UnityEditor.iOS.Xcode.PBX
{
    internal partial class PBXObjectData
    {
    }

    internal partial class PBXProjectObjectData : PBXObjectData
    {
        public string entitlementsFile;
    }

    internal abstract partial class SectionBase
    {
        protected SectionBase() { }
    }

    internal partial class KnownSectionBase<T> : SectionBase where T : PBXObjectData, new()
    {
        public KnownSectionBase(string sectionName) { }

        public T this[string guid] => null;
    }

    internal partial class PBXProjectSection : KnownSectionBase<PBXProjectObjectData>
    {
        public PBXProjectSection() : base("PBXProject") { }

        public PBXProjectObjectData project { get; } = new PBXProjectObjectData();
    }

    internal enum PBXFileType
    {
        NotBuildable = 0,
        Framework = 1,
        Source = 2,
        Header = 3,
        Resource = 4,
        CopyFile = 5,
        ShellScript = 6,
    }

    internal partial class FileTypeUtils
    {
        internal partial class FileTypeDesc
        {
            public string name;
            public PBXFileType type;
            public bool isExplicit;

            public FileTypeDesc(string typeName, PBXFileType type)
            {
                this.name = typeName;
                this.type = type;
                this.isExplicit = false;
            }

            public FileTypeDesc(string typeName, PBXFileType type, bool isExplicit)
            {
                this.name = typeName;
                this.type = type;
                this.isExplicit = isExplicit;
            }
        }

        private static Dictionary<string, FileTypeDesc> types = new Dictionary<string, FileTypeDesc>
        {
            { "a", new FileTypeDesc("archive.ar", PBXFileType.Framework) },
            { "app", new FileTypeDesc("wrapper.application", PBXFileType.NotBuildable, true) },
            { "appex", new FileTypeDesc("wrapper.app-extension", PBXFileType.CopyFile) },
            { "bundle", new FileTypeDesc("wrapper.plug-in", PBXFileType.Resource) },
            { "c", new FileTypeDesc("sourcecode.c.c", PBXFileType.Source) },
            { "cc", new FileTypeDesc("sourcecode.cpp.cpp", PBXFileType.Source) },
            { "cpp", new FileTypeDesc("sourcecode.cpp.cpp", PBXFileType.Source) },
            { "dylib", new FileTypeDesc("compiled.mach-o.dylib", PBXFileType.Framework) },
            { "framework", new FileTypeDesc("wrapper.framework", PBXFileType.Framework) },
            { "h", new FileTypeDesc("sourcecode.c.h", PBXFileType.Header) },
            { "hpp", new FileTypeDesc("sourcecode.cpp.h", PBXFileType.Header) },
            { "m", new FileTypeDesc("sourcecode.c.objc", PBXFileType.Source) },
            { "mm", new FileTypeDesc("sourcecode.cpp.objcpp", PBXFileType.Source) },
            { "plist", new FileTypeDesc("text.plist.xml", PBXFileType.Resource) },
            { "png", new FileTypeDesc("image.png", PBXFileType.Resource) },
            { "swift", new FileTypeDesc("sourcecode.swift", PBXFileType.Source) },
            { "tbd", new FileTypeDesc("sourcecode.text-based-dylib-definition", PBXFileType.Framework) },
            { "xcassets", new FileTypeDesc("folder.assetcatalog", PBXFileType.Resource) },
            { "xcframework", new FileTypeDesc("wrapper.xcframework", PBXFileType.Framework) },
            { "xib", new FileTypeDesc("file.xib", PBXFileType.Resource) },
        };
    }
}
