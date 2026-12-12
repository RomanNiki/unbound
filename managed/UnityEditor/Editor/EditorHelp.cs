using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEditor.Presets;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Networking;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// Documentation URL lookup and redirection helpers for <see cref="Help"/>, measured against
    /// Unity 6000.0.71f1 (<c>tests/projects/editorhelpunsupported</c> and
    /// <c>tests/projects/editortitlebar</c>). Unmeasured release families report
    /// <see cref="Stubs.NotImplemented"/>.
    /// </summary>
    public partial class Help
    {
        const string k_MonoScriptReference = "file:///unity/ScriptReference/MonoBehaviour.html";
        const string k_AbsoluteURI = "file:///unity/";
        const string k_AbsoluteFileRef = "file:///";
        const string k_RedirectManifest = "redirect.json";

        static readonly Dictionary<string, string> s_UrlCache = new Dictionary<string, string>(StringComparer.Ordinal);
        static string s_BaseDocumentationUrl;
        static Dictionary<string, string> s_LocalRedirectionMapping = new Dictionary<string, string>(StringComparer.Ordinal);

        static readonly string[] s_DocRedirectServer =
        {
            "",
            "https://docs-redirects.test.it.unity3d.com",
            "https://docs-redirects.stg.it.unity3d.com",
            "https://docs-redirects.prd.it.unity3d.com",
            "https://docs-redirects.unity.com",
        };

        internal static string k_AlphaReleaseNotesUrlBase = "https://unity3d.com/unity/alpha/";
        internal static string k_BetaReleaseNotesUrlBase = "https://unity3d.com/unity/beta/";
        internal static string k_ReleaseNotesUrlBase = "https://unity3d.com/unity/whats-new/";
        internal static string k_ThirdPartyBookMark = "#third-party-notices";

        internal enum DocRedirectionServer
        {
            None = 0,
            Test = 1,
            Staging = 2,
            Production = 3,
            PublicRedirect = 4,
        }

        internal static DocRedirectionServer docRedirectionServer
        {
            get
            {
                if (!Compat.EditorTitlebarMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Help.docRedirectionServer");
                    return default;
                }
                return (DocRedirectionServer)EditorPrefs.GetInt("Help.docRedirectionServer", (int)DocRedirectionServer.PublicRedirect);
            }
            set
            {
                if (!Compat.EditorTitlebarMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Help.docRedirectionServer");
                    return;
                }
                EditorPrefs.SetInt("Help.docRedirectionServer", (int)value);
                s_BaseDocumentationUrl = null;
                s_UrlCache.Clear();
            }
        }

        internal static string baseDocumentationUrl
        {
            get
            {
                if (!Compat.EditorTitlebarMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Help.baseDocumentationUrl");
                    return null;
                }
                if (s_BaseDocumentationUrl == null)
                    baseDocumentationUrl = GetDefaultDocumentationBaseUrl();
                return s_BaseDocumentationUrl;
            }
            set
            {
                if (!Compat.EditorTitlebarMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Help.baseDocumentationUrl");
                    return;
                }
                s_BaseDocumentationUrl = value;
                InitDocumentation();
            }
        }

        public static bool HasHelpForObject(Object obj)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.HasHelpForObject");
                return false;
            }
            return HasHelpForObject(obj, true);
        }

        public static string GetHelpURLForObject(Object obj)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.GetHelpURLForObject");
                return null;
            }
            return GetHelpURLForObject(obj, true);
        }

        public static void ShowHelpForObject(Object obj)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.ShowHelpForObject");
                return;
            }
            var url = GetHelpURLForObject(obj, true);
            if (string.IsNullOrEmpty(url)) return;
            BrowseURL(url);
        }

        public static void ShowHelpPage(string page)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.ShowHelpPage");
                return;
            }
            var topicUri = new Uri(page);
            var topic = topicUri.GetLeftPart(UriPartial.Path);
            var anchor = topicUri.Fragment;
            var path = FindHelpNamed(topic);

            bool isUrl = Uri.IsWellFormedUriString(path, UriKind.Absolute);
            if (anchor != "")
            {
                path = $"{path}{anchor}";
                if (!isUrl)
                    path = "file://" + path;
            }

            BrowseURL(path);
        }

        internal static void ShowNamedHelp(string topic)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.ShowNamedHelp");
                return;
            }
            ShowHelpPage(topic);
        }

        public static void BrowseURL(string url)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.BrowseURL");
                return;
            }
            if (string.IsNullOrEmpty(url)) return;
            if (Uri.IsWellFormedUriString(url, UriKind.Absolute))
                Application.OpenURL(url);
            else
                Application.OpenURL($"file://{url}");
        }

        internal static bool HasHelpForObject(Object obj, bool defaultToMonoBehaviour)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.HasHelpForObject");
                return false;
            }
            return !string.IsNullOrEmpty(GetHelpURLForObject(obj, defaultToMonoBehaviour));
        }

        internal static string GetNiceHelpNameForObject(Object obj)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.GetNiceHelpNameForObject");
                return null;
            }
            return GetNiceHelpNameForObject(obj, true);
        }

        internal static string GetNiceHelpNameForObject(Object obj, bool defaultToMonoBehaviour)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.GetNiceHelpNameForObject");
                return null;
            }
            var helpTopic = HelpFileNameForObject(obj);
            if (!defaultToMonoBehaviour || HasNamedHelp(helpTopic))
            {
                int dashIndex = helpTopic.IndexOf('-');
                if (dashIndex != -1)
                    return helpTopic.Substring(dashIndex + 1);

                switch (obj)
                {
                    case SceneAsset:
                        return nameof(SceneAsset);
                    case LightingDataAsset:
                        return nameof(LightingDataAsset);
                }
            }
            else if (obj is Component || obj is MonoScript)
            {
                return "MonoBehaviour";
            }

            return helpTopic;
        }

        internal static string GetHelpURLForObject(Object obj, bool defaultToMonoBehaviour)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.GetHelpURLForObject");
                return null;
            }
            if (obj == null || !obj)
                return "";

            var attrs = obj.GetType().GetCustomAttributes(typeof(HelpURLAttribute), true);
            if (attrs.Length > 0)
            {
                var attr = (HelpURLAttribute)attrs[0];
                var url = attr.URL;
                if (!string.IsNullOrEmpty(attr.m_DispatchingFieldName))
                {
                    var field = obj.GetType().GetField(
                        attr.m_DispatchingFieldName,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (field != null)
                    {
                        var value = field.GetValue(obj);
                        if (value != null)
                        {
                            var valueAttrs = value.GetType().GetCustomAttributes(typeof(HelpURLAttribute), true);
                            if (valueAttrs.Length > 0)
                            {
                                var targetUrl = ((HelpURLAttribute)valueAttrs[0]).m_Url;
                                if (!string.IsNullOrEmpty(targetUrl))
                                    url = targetUrl;
                            }
                        }
                    }
                }

                if (url == null)
                    return "";

                if (IsURL(url))
                    return url;

                return FindHelpNamed(url);
            }

            var topicForObject = HelpFileNameForObject(obj);
            if (HasNamedHelp(topicForObject))
                return FindHelpNamed(topicForObject);

            if (defaultToMonoBehaviour && (obj is Component || obj is MonoScript))
                return FindHelpNamed(k_MonoScriptReference);

            return "";
        }

        internal static void ClearCache()
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.ClearCache");
                return;
            }
            s_UrlCache.Clear();
        }

        internal static string TranslateURIForRedirection(string uri)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.TranslateURIForRedirection");
                return null;
            }
            if (uri != null && docRedirectionServer != DocRedirectionServer.None && !IsLocalPath(uri))
            {
                var version = InternalEditorUtility.GetUnityVersion();
                if (uri.Equals(string.Join("/", baseDocumentationUrl, "Manual", "index.html"), StringComparison.OrdinalIgnoreCase))
                    uri = $"{baseDocumentationUrl}/?section=manual&version={version.Major}.{version.Minor}";
                if (uri.Equals(string.Join("/", baseDocumentationUrl, "ScriptReference", "index.html"), StringComparison.OrdinalIgnoreCase))
                    uri = $"{baseDocumentationUrl}/?section=api&version={version.Major}.{version.Minor}";
            }
            return uri;
        }

        internal static string FindHelpNamed(string topic)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.FindHelpNamed");
                return null;
            }
            if (s_UrlCache.TryGetValue(topic, out var cached))
                return cached;

            string documentPath;
            if (topic.StartsWith(k_AbsoluteURI, StringComparison.Ordinal))
            {
                documentPath = GetURLPath(true, baseDocumentationUrl, topic.Substring(k_AbsoluteURI.Length));
            }
            else if (topic.StartsWith(k_AbsoluteFileRef, StringComparison.Ordinal))
            {
                documentPath = topic.Substring(k_AbsoluteFileRef.Length);
            }
            else if (!IsLocalPath(topic))
            {
                documentPath = topic;
            }
            else
            {
                topic = UnityWebRequest.UnEscapeURL(topic);
                if (IsLocalPath(baseDocumentationUrl))
                {
                    if (!TryRedirect(ref topic))
                        topic = $"Manual/{topic}";
                    documentPath = GetURLPath(true, baseDocumentationUrl, topic);
                }
                else if (docRedirectionServer == DocRedirectionServer.None)
                {
                    topic = $"Manual/{topic}";
                    documentPath = GetURLPath(true, baseDocumentationUrl, topic);
                }
                else
                {
                    documentPath = GetURLPath(false, baseDocumentationUrl, topic);
                    var version = InternalEditorUtility.GetUnityVersion();
                    documentPath += $"?version={version.Major}.{version.Minor}";
                }
            }

            if (IsLocalPath(documentPath))
            {
                documentPath = Uri.UnescapeDataString(documentPath);
                if (!File.Exists(documentPath))
                    documentPath = "";
            }

            documentPath = TranslateURIForRedirection(documentPath);
            s_UrlCache[topic] = documentPath;
            return documentPath;
        }

        internal static bool TryRedirect(ref string topicName)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.TryRedirect");
                return false;
            }
            if (topicName != null && s_LocalRedirectionMapping.TryGetValue(topicName, out var target))
            {
                topicName = target;
                return true;
            }
            return false;
        }

        internal static string HelpFileNameForObject(Object obj)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.HelpFileNameForObject");
                return null;
            }
            var type = obj.GetType();
            if (type.IsSubclassOf(typeof(MonoBehaviour)))
                return $"script-{type.Name}";

            return obj switch
            {
                Terrain => "script-Terrain",
                AudioImporter => "class-AudioClip",
                EditorSettings => "class-EditorManager",
                SceneAsset => "CreatingScenes",
                LightingDataAsset => "LightmapSnapshot",
                PrefabImporter => "Prefabs",
                Preset => "Presets",
                MonoImporter => "ScriptedImporters",
                MonoScript => "class-TextAsset",
                DefaultAsset => "",
                _ when IsTypeOrDerived(type, "UnityEditor.Audio.AudioMixerController")
                    || IsTypeOrDerived(type, "UnityEditor.Audio.AudioMixerGroupController") => "class-AudioMixer",
                _ when IsTypeOrDerived(type, "UnityEditor.VideoClipImporter") => "class-VideoClip",
                _ when IsTypeOrDerived(type, "UnityEngine.StreamingController") => "TextureStreaming-configure",
                _ => $"class-{type.Name}",
            };
        }

        static bool IsTypeOrDerived(Type type, string fullName)
        {
            for (var t = type; t != null; t = t.BaseType)
                if (t.FullName == fullName) return true;
            return false;
        }

        internal static void OpenReleaseNotes()
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.OpenReleaseNotes");
                return;
            }
            var url = GetReleaseNotesUrl(InternalEditorUtility.GetUnityVersionDigits(), InternalEditorUtility.GetUnityDisplayVersion());
            Application.OpenURL(url);
        }

        internal static void OpenThirdPartyNotices()
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.OpenThirdPartyNotices");
                return;
            }
            var url = GetReleaseNotesUrl(InternalEditorUtility.GetUnityVersionDigits(), InternalEditorUtility.GetUnityDisplayVersion()) + k_ThirdPartyBookMark;
            Application.OpenURL(url);
        }

        internal static string GetReleaseNotesUrl(string digitsOnlyVersion, string displayVersion)
        {
            if (!Compat.EditorTitlebarMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Help.GetReleaseNotesUrl");
                return null;
            }
            if (displayVersion != null && (displayVersion.Contains('a') || displayVersion.Contains('b')))
            {
                var m = Regex.Match(displayVersion, @"(\d+\.\d+\.[a-z0-9]+)\.\d+");
                if (m.Success)
                    displayVersion = m.Groups[1].Value;

                return displayVersion.Contains('a')
                    ? $"{k_AlphaReleaseNotesUrlBase}{displayVersion}"
                    : $"{k_BetaReleaseNotesUrlBase}{displayVersion}";
            }

            return $"{k_ReleaseNotesUrlBase}{digitsOnlyVersion}";
        }

        static string GetDefaultDocumentationBaseUrl()
        {
            var version = InternalEditorUtility.GetUnityVersion();
            return $"https://docs.unity3d.com/{version.Major}.{version.Minor}/Documentation";
        }

        static void InitDocumentation()
        {
            s_UrlCache.Clear();
            if (!string.IsNullOrEmpty(s_BaseDocumentationUrl) && !IsLocalPath(s_BaseDocumentationUrl) && docRedirectionServer != DocRedirectionServer.None)
            {
                int idx = (int)docRedirectionServer;
                if (idx >= 0 && idx < s_DocRedirectServer.Length)
                    s_BaseDocumentationUrl = s_DocRedirectServer[idx];
            }
            else
            {
                s_LocalRedirectionMapping = new Dictionary<string, string>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(s_BaseDocumentationUrl))
                {
                    var redirectFile = Path.Combine(s_BaseDocumentationUrl, k_RedirectManifest);
                    if (File.Exists(redirectFile))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(redirectFile));
                            if (doc.RootElement.TryGetProperty("redirects", out var redirects) &&
                                redirects.ValueKind == JsonValueKind.Object)
                            {
                                foreach (var prop in redirects.EnumerateObject())
                                    s_LocalRedirectionMapping[prop.Name] = prop.Value.ToString();
                            }
                        }
                        catch (Exception)
                        {
                            Debug.LogError($"Cannot load redirect manifest: {redirectFile}");
                        }
                    }
                }
            }
        }

        static bool IsURL(string path) =>
            path.StartsWith("http://", StringComparison.Ordinal) ||
            path.StartsWith("https://", StringComparison.Ordinal) ||
            path.StartsWith(k_AbsoluteFileRef, StringComparison.Ordinal);

        static bool IsLocalPath(string path) =>
            !path.StartsWith("http://", StringComparison.Ordinal) &&
            !path.StartsWith("https://", StringComparison.Ordinal);

        static string GetURLPath(bool forceHtml, params string[] tokens)
        {
            var path = string.Join("/", tokens);
            if (forceHtml && !path.EndsWith(".html", StringComparison.Ordinal))
                path += ".html";
            return path;
        }

        static bool HasNamedHelp(string topic) =>
            !string.IsNullOrEmpty(topic) && !string.IsNullOrEmpty(FindHelpNamed(topic));
    }
}
