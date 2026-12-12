using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using Unbound.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// Internal JSON encoder/decoder matching Unity 6000.0.71f1's <c>UnityEditor.Json</c>
    /// (<c>tests/projects/editorjsonbuild</c>). Gated on <see cref="Compat.EditorJsonBuildHelpersMeasured"/>
    /// so unmeasured release families keep reporting <see cref="Stubs.NotImplemented"/>.
    /// </summary>
    internal static partial class Json
    {
        public static object Deserialize(string json)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Json.Deserialize");
                return default;
            }
            if (json == null) return null;
            using var reader = new StringReader(json);
            return ReadValue(reader);
        }

        public static string Serialize(object obj, bool pretty = false, string indentText = "  ")
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Json.Serialize");
                return default;
            }
            var sb = new StringBuilder();
            WriteValue(sb, obj, pretty, indentText ?? "", 0);
            return sb.ToString();
        }

        enum Token
        {
            None,
            CurlyOpen,
            CurlyClose,
            SquaredOpen,
            SquaredClose,
            Colon,
            Comma,
            String,
            Number,
            True,
            False,
            Null,
        }

        const string k_WordBreak = "{}[],:\"";

        static bool IsWordBreak(char c) => char.IsWhiteSpace(c) || k_WordBreak.IndexOf(c) != -1;

        static char PeekChar(StringReader r) => Convert.ToChar(r.Peek());

        static char NextChar(StringReader r) => Convert.ToChar(r.Read());

        static void SkipWhitespace(StringReader r)
        {
            while (char.IsWhiteSpace(PeekChar(r)))
            {
                r.Read();
                if (r.Peek() == -1) break;
            }
        }

        static string ReadWord(StringReader r)
        {
            var sb = new StringBuilder();
            while (!IsWordBreak(PeekChar(r)))
            {
                sb.Append(NextChar(r));
                if (r.Peek() == -1) break;
            }
            return sb.ToString();
        }

        static Token NextToken(StringReader r)
        {
            SkipWhitespace(r);
            if (r.Peek() == -1) return Token.None;
            switch (PeekChar(r))
            {
                case '{': return Token.CurlyOpen;
                case '}': r.Read(); return Token.CurlyClose;
                case '[': return Token.SquaredOpen;
                case ']': r.Read(); return Token.SquaredClose;
                case ',': r.Read(); return Token.Comma;
                case '"': return Token.String;
                case ':': return Token.Colon;
                case '0':
                case '1':
                case '2':
                case '3':
                case '4':
                case '5':
                case '6':
                case '7':
                case '8':
                case '9':
                case '-':
                    return Token.Number;
            }
            return ReadWord(r) switch
            {
                "false" => Token.False,
                "true" => Token.True,
                "null" => Token.Null,
                _ => Token.None,
            };
        }

        static object ReadValue(StringReader r) => ReadByToken(r, NextToken(r));

        static object ReadByToken(StringReader r, Token token) => token switch
        {
            Token.String => ReadString(r),
            Token.Number => ReadNumber(r),
            Token.CurlyOpen => ReadObject(r),
            Token.SquaredOpen => ReadArray(r),
            Token.True => true,
            Token.False => false,
            Token.Null => null,
            _ => null,
        };

        static Dictionary<string, object> ReadObject(StringReader r)
        {
            var table = new Dictionary<string, object>();
            r.Read(); // opening '{'
            while (true)
            {
                switch (NextToken(r))
                {
                    case Token.None: return null;
                    case Token.Comma: continue;
                    case Token.CurlyClose: return table;
                    default:
                        string name = ReadString(r);
                        if (name == null) return null;
                        if (NextToken(r) != Token.Colon) return null;
                        r.Read(); // ':'
                        table[name] = ReadValue(r);
                        break;
                }
            }
        }

        static List<object> ReadArray(StringReader r)
        {
            var list = new List<object>();
            r.Read(); // opening '['
            while (true)
            {
                var token = NextToken(r);
                switch (token)
                {
                    case Token.None: return null;
                    case Token.Comma: continue;
                    case Token.SquaredClose: return list;
                    default:
                        list.Add(ReadByToken(r, token));
                        break;
                }
            }
        }

        static string ReadString(StringReader r)
        {
            var sb = new StringBuilder();
            r.Read(); // opening '"'
            while (r.Peek() != -1)
            {
                char c = NextChar(r);
                if (c == '"') break;
                if (c == '\\')
                {
                    if (r.Peek() == -1) break;
                    char esc = NextChar(r);
                    switch (esc)
                    {
                        case '"':
                        case '\\':
                        case '/':
                            sb.Append(esc);
                            break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            var hex = new char[4];
                            for (int i = 0; i < 4; i++) hex[i] = NextChar(r);
                            sb.Append((char)Convert.ToInt32(new string(hex), 16));
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        static object ReadNumber(StringReader r)
        {
            string number = ReadWord(r);
            if (long.TryParse(number, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedLong))
                return parsedLong;
            double.TryParse(number, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedDouble);
            return parsedDouble;
        }

        static void AppendIndent(StringBuilder sb, string indentText, int count)
        {
            for (int i = 0; i < count; i++) sb.Append(indentText);
        }

        static void WriteValue(StringBuilder sb, object value, bool pretty, string indentText, int indent)
        {
            if (value == null || value is Delegate)
            {
                sb.Append("null");
            }
            else if (value is string s)
            {
                WriteString(sb, s);
            }
            else if (value is bool b)
            {
                sb.Append(b ? "true" : "false");
            }
            else if (value is IList list)
            {
                WriteArray(sb, list, pretty, indentText, indent);
            }
            else if (value is IDictionary dict)
            {
                WriteObject(sb, dict, pretty, indentText, indent);
            }
            else if (value is char c)
            {
                WriteString(sb, new string(c, 1));
            }
            else if (value is float f)
            {
                sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
            }
            else if (value is int || value is uint || value is long || value is sbyte
                     || value is byte || value is short || value is ushort || value is ulong)
            {
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
            }
            else if (value is double || value is decimal)
            {
                sb.Append(Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture));
            }
            else
            {
                var map = new Dictionary<string, object>();
                var type = value.GetType();
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
                    map.Add(field.Name, field.GetValue(value));
                foreach (var prop in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
                    map.Add(prop.Name, prop.GetValue(value, null));
                WriteObject(sb, map, pretty, indentText, indent);
            }
        }

        static void WriteObject(StringBuilder sb, IDictionary obj, bool pretty, string indentText, int indent)
        {
            if (pretty && obj.Keys.Count == 0)
            {
                sb.Append("{}");
                return;
            }
            sb.Append('{');
            if (pretty) sb.Append('\n');
            bool first = true;
            foreach (object key in obj.Keys)
            {
                if (!first)
                {
                    sb.Append(',');
                    if (pretty) sb.Append('\n');
                }
                if (pretty) AppendIndent(sb, indentText, indent + 1);
                WriteString(sb, key.ToString());
                sb.Append(':');
                if (pretty) sb.Append(' ');
                WriteValue(sb, obj[key], pretty, indentText, indent + 1);
                first = false;
            }
            if (pretty)
            {
                sb.Append('\n');
                AppendIndent(sb, indentText, indent);
            }
            sb.Append('}');
        }

        static void WriteArray(StringBuilder sb, IList arr, bool pretty, string indentText, int indent)
        {
            if (pretty && arr.Count == 0)
            {
                sb.Append("[]");
                return;
            }
            sb.Append('[');
            if (pretty) sb.Append('\n');
            bool first = true;
            foreach (object item in arr)
            {
                if (!first)
                {
                    sb.Append(',');
                    if (pretty) sb.Append('\n');
                }
                if (pretty) AppendIndent(sb, indentText, indent + 1);
                WriteValue(sb, item, pretty, indentText, indent + 1);
                first = false;
            }
            if (pretty)
            {
                sb.Append('\n');
                AppendIndent(sb, indentText, indent);
            }
            sb.Append(']');
        }

        static void WriteString(StringBuilder sb, string str)
        {
            sb.Append('"');
            for (int i = 0; i < str.Length; i++)
            {
                char c = str[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        int cp = c;
                        if (cp >= 32 && cp <= 126) sb.Append(c);
                        else sb.Append("\\u").Append(cp.ToString("x4", CultureInfo.InvariantCulture));
                        break;
                }
            }
            sb.Append('"');
        }
    }

    /// <summary>
    /// Converts <see cref="BuildTarget"/> to <see cref="RuntimePlatform"/> matching Unity 6000.0.71f1
    /// (<c>tests/projects/editorjsonbuild</c>).
    /// </summary>
    internal static partial class BuildTargetConverter
    {
        public static RuntimePlatform TryConvertToRuntimePlatform(BuildTarget buildTarget)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildTargetConverter.TryConvertToRuntimePlatform");
                return default;
            }
            return buildTarget switch
            {
                BuildTarget.StandaloneLinux64 or BuildTarget.LinuxHeadlessSimulation => RuntimePlatform.LinuxPlayer,
                BuildTarget.StandaloneOSX => RuntimePlatform.OSXPlayer,
                BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => RuntimePlatform.WindowsPlayer,
                BuildTarget.WSAPlayer => RuntimePlatform.WSAPlayerARM,
                BuildTarget.iOS => RuntimePlatform.IPhonePlayer,
                BuildTarget.WebGL => RuntimePlatform.WebGLPlayer,
                BuildTarget.EmbeddedLinux => RuntimePlatform.EmbeddedLinuxArm64,
                BuildTarget.QNX => RuntimePlatform.QNXArm64,
                BuildTarget.GameCoreXboxSeries => RuntimePlatform.GameCoreXboxSeries,
                _ => Enum.Parse<RuntimePlatform>(buildTarget.ToString()),
            };
        }
    }

    /// <summary>
    /// Project boot-config entry helpers and streaming assets manifest lookup on
    /// <see cref="PostprocessBuildPlayer"/> measured on Unity 6000.0.71f1
    /// (<c>tests/projects/editorjsonbuild</c>).
    /// </summary>
    internal static partial class PostprocessBuildPlayer
    {
        internal const string StreamingAssets = "Assets/StreamingAssets";

        static readonly Dictionary<string, string> s_ProjectBootConfigEntries = new Dictionary<string, string>();

        internal static void AddProjectBootConfigKey(string key)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.AddProjectBootConfigKey");
                return;
            }
            AddProjectBootConfigKeyValue(key, null);
        }

        internal static void AddProjectBootConfigKeyValue(string key, string value)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.AddProjectBootConfigKeyValue");
                return;
            }
            s_ProjectBootConfigEntries[key] = value;
        }

        internal static bool RemoveProjectBootConfigKey(string key)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.RemoveProjectBootConfigKey");
                return default;
            }
            return s_ProjectBootConfigEntries.Remove(key);
        }

        internal static bool GetProjectBootConfigKeyValue(string key, out string value)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                value = default;
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.GetProjectBootConfigKeyValue");
                return default;
            }
            return s_ProjectBootConfigEntries.TryGetValue(key, out value);
        }

        internal static void ClearProjectBootConfigEntries()
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.ClearProjectBootConfigEntries");
                return;
            }
            s_ProjectBootConfigEntries.Clear();
        }

        internal static void ClearForDomainReload() => s_ProjectBootConfigEntries.Clear();

        internal static string GetStreamingAssetsBundleManifestPath()
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.GetStreamingAssetsBundleManifestPath");
                return default;
            }
            var projectRoot = ProjectInfo.ProjectPath;
            var saDir = string.IsNullOrEmpty(projectRoot) ? StreamingAssets : Path.Combine(projectRoot, StreamingAssets);
            if (Directory.Exists(saDir))
            {
                var fullPath = Path.Combine(saDir, "StreamingAssets.manifest");
                if (File.Exists(fullPath))
                    return Path.Combine(StreamingAssets, "StreamingAssets.manifest");
            }
            return "";
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static string GetExtensionForBuildTarget(BuildTargetGroup targetGroup, BuildTarget target, BuildOptions options)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.GetExtensionForBuildTarget");
                return default;
            }
            return GetExtensionForBuildTarget(target, EditorUserBuildSettings.GetActiveSubtargetFor(target), options);
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static string GetExtensionForBuildTarget(BuildTarget target, BuildOptions options)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.GetExtensionForBuildTarget");
                return default;
            }
            return GetExtensionForBuildTarget(target, EditorUserBuildSettings.GetActiveSubtargetFor(target), options);
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static string GetExtensionForBuildTarget(BuildTarget target, int subtarget, BuildOptions options)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.GetExtensionForBuildTarget");
                return default;
            }
            if (target == BuildTarget.NoTarget)
                throw new ArgumentException("target must be valid");
            if (!BuildPipeline.IsBuildPlatformSupported(target))
                return string.Empty;
            switch (target)
            {
                case BuildTarget.Android:
                    return EditorUserBuildSettings.exportAsGoogleAndroidProject
                        ? ""
                        : (EditorUserBuildSettings.buildAppBundle ? "aab" : "apk");
                case BuildTarget.iOS:
                    return "";
                case BuildTarget.StandaloneOSX:
                    return (StandaloneBuildSubtarget)subtarget == StandaloneBuildSubtarget.Server ? "" : "app";
                case BuildTarget.StandaloneLinux64:
                    return "x86_64";
                default:
                    Stubs.Ignored($"UnityEditor.PostprocessBuildPlayer.GetExtensionForBuildTarget.{target}",
                        "is not measured for this installed build target yet");
                    return "";
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static bool SupportsInstallInBuildFolder(BuildTarget target)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.SupportsInstallInBuildFolder");
                return default;
            }
            if (target == BuildTarget.NoTarget)
                throw new ArgumentException("target must be valid");
            if (!BuildPipeline.IsBuildPlatformSupported(target))
                return false;
            switch (target)
            {
                case BuildTarget.Android:
                case BuildTarget.iOS:
                case BuildTarget.StandaloneOSX:
                case BuildTarget.StandaloneLinux64:
                    return true;
                default:
                    Stubs.Ignored($"UnityEditor.PostprocessBuildPlayer.SupportsInstallInBuildFolder.{target}",
                        "is not measured for this installed build target yet");
                    return false;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static bool SupportsLz4Compression(BuildTargetGroup targetGroup, BuildTarget target)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.SupportsLz4Compression");
                return default;
            }
            return SupportsLz4Compression(target);
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static bool SupportsLz4Compression(BuildTarget target)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PostprocessBuildPlayer.SupportsLz4Compression");
                return default;
            }
            if (target == BuildTarget.NoTarget)
                throw new ArgumentException("target must be valid");
            if (!BuildPipeline.IsBuildPlatformSupported(target))
                return false;
            switch (target)
            {
                case BuildTarget.Android:
                case BuildTarget.iOS:
                case BuildTarget.StandaloneOSX:
                case BuildTarget.StandaloneLinux64:
                    return true;
                default:
                    Stubs.Ignored($"UnityEditor.PostprocessBuildPlayer.SupportsLz4Compression.{target}",
                        "is not measured for this installed build target yet");
                    return false;
            }
        }
    }

    /// <summary>
    /// Additional path, state, and audio-mute helpers on <see cref="EditorUtility"/> measured on
    /// Unity 6000.0.71f1 (<c>tests/projects/editorjsonbuild</c>).
    /// </summary>
    public partial class EditorUtility
    {
        internal delegate void AudioMasterMuteWasUpdated(bool value);
        static AudioMasterMuteWasUpdated s_OnAudioMasterMuteWasUpdated;
        internal static event AudioMasterMuteWasUpdated onAudioMasterMuteWasUpdated
        {
            add
            {
                if (!Compat.EditorJsonBuildHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorUtility.onAudioMasterMuteWasUpdated");
                    return;
                }
                s_OnAudioMasterMuteWasUpdated += value;
            }
            remove
            {
                if (!Compat.EditorJsonBuildHelpersMeasured) return;
                s_OnAudioMasterMuteWasUpdated -= value;
            }
        }

        static void NotifyAudioMasterMuteChanged(bool value) => s_OnAudioMasterMuteWasUpdated?.Invoke(value);

        internal static bool Internal_AudioMasterMute
        {
            get
            {
                if (!Compat.EditorJsonBuildHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorUtility.Internal_AudioMasterMute");
                    return default;
                }
                return s_AudioMasterMute;
            }
            set
            {
                if (!Compat.EditorJsonBuildHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorUtility.Internal_AudioMasterMute");
                    return;
                }
                s_AudioMasterMute = value;
            }
        }

        internal static bool audioProfilingEnabled
        {
            get
            {
                if (!Compat.EditorJsonBuildHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorUtility.audioProfilingEnabled");
                    return default;
                }
                return false;
            }
        }

        internal static bool isInSafeMode
        {
            get
            {
                if (!Compat.EditorJsonBuildHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorUtility.isInSafeMode");
                    return default;
                }
                return false;
            }
        }

        public static bool IsUnityExtensionsInitialized()
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.IsUnityExtensionsInitialized");
                return default;
            }
            return true;
        }

        internal static bool IsWindows10OrGreater()
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.IsWindows10OrGreater");
                return default;
            }
            return OperatingSystem.IsWindowsVersionAtLeast(10);
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        [Obsolete("ExtractOggFile has no effect anymore", false)]
        public static bool ExtractOggFile(Object obj, string path)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.ExtractOggFile");
                return default;
            }
            return false;
        }

        internal static string GetInvalidFilenameChars()
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.GetInvalidFilenameChars");
                return default;
            }
            return "/?<>\\:*|\"";
        }

        internal static string GetTransformPath(Transform tform)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.GetTransformPath");
                return default;
            }
            if (tform.parent == null)
                return "/" + tform.name;
            return GetTransformPath(tform.parent) + "/" + tform.name;
        }

        internal static string GetHierarchyPath(GameObject gameObject, bool includeScene = true)
        {
            if (!Compat.EditorJsonBuildHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.GetHierarchyPath");
                return default;
            }
            if (gameObject == null) return string.Empty;
            var sb = new StringBuilder(64);
            if (includeScene)
            {
                var sceneName = gameObject.scene.name;
                if (sceneName == string.Empty)
                {
                    var prefabStage = PrefabStageUtility.GetPrefabStage(gameObject);
                    sceneName = prefabStage != null ? "Prefab Stage" : "Unsaved Scene";
                }
                sb.Append(sceneName);
            }
            sb.Append(GetTransformPath(gameObject.transform));
            return sb.ToString();
        }
    }
}
