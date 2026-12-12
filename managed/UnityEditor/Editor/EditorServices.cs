using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Analytics;

namespace UnityEditor
{
    /// <summary>
    /// The Editor's analytics, answering as the Editor does with analytics on (measured: enabled,
    /// events accepted); Unbound sends nothing anywhere, events are dropped.
    /// </summary>
    public static partial class EditorAnalytics
    {
        static bool s_Enabled = true;
        static bool s_RecordEvents;
        static bool s_SendImmediately;

        public static bool enabled { get => s_Enabled; set => s_Enabled = value; }

        public static bool recordEventsEnabled { get => s_RecordEvents; set => s_RecordEvents = value; }

        public static bool SendAnalyticsEventsImmediately { get => s_SendImmediately; set => s_SendImmediately = value; }

        public static AnalyticsResult SendAnalytic(IAnalytic analytic)
        {
            if (analytic == null) throw new ArgumentNullException(nameof(analytic));
            bool described = false;
            foreach (var attribute in analytic.GetType().GetCustomAttributes(true))
                if (attribute.GetType().FullName == "UnityEngine.Analytics.AnalyticInfoAttribute") described = true;
            if (!described)
            {
                Debug.LogError($"{analytic.GetType()} must contain an attribute of AnalyticInfoAttribute");
                return AnalyticsResult.InvalidData;
            }
            return AnalyticsResult.Ok;
        }

        [global::System.@ObsoleteAttribute("Editor Analytics APIs have changed significantly, please see: https://docs.editor-data.unity3d.com/Contribute/EditorAnalytics/cs_guide/")] public static AnalyticsResult RegisterEventWithLimit(string eventName, int maxEventPerHour, int maxItems, string vendorKey) => AnalyticsResult.Ok;

        [global::System.@ObsoleteAttribute("Editor Analytics APIs have changed significantly, please see: https://docs.editor-data.unity3d.com/Contribute/EditorAnalytics/cs_guide/")] public static AnalyticsResult RegisterEventWithLimit(string eventName, int maxEventPerHour, int maxItems, string vendorKey, int ver) => AnalyticsResult.Ok;

        [global::System.@ObsoleteAttribute("Editor Analytics APIs have changed significantly, please see: https://docs.editor-data.unity3d.com/Contribute/EditorAnalytics/cs_guide/")] public static AnalyticsResult SendEventWithLimit(string eventName, object parameters) => AnalyticsResult.Ok;

        [global::System.@ObsoleteAttribute("Editor Analytics APIs have changed significantly, please see: https://docs.editor-data.unity3d.com/Contribute/EditorAnalytics/cs_guide/")] public static AnalyticsResult SendEventWithLimit(string eventName, object parameters, int ver) => AnalyticsResult.Ok;

        [global::System.@ObsoleteAttribute("Editor Analytics APIs have changed significantly, please see: https://docs.editor-data.unity3d.com/Contribute/EditorAnalytics/cs_guide/")] public static AnalyticsResult SetEventWithLimitEndPoint(string eventName, string endPoint, int ver) => AnalyticsResult.Ok;
    }

    public static partial class EditorAnalyticsSessionInfo
    {
        static readonly long s_Id = System.Random.Shared.NextInt64(1, long.MaxValue);
        static readonly System.Diagnostics.Stopwatch s_Elapsed = System.Diagnostics.Stopwatch.StartNew();
        static readonly string s_UserId = Guid.NewGuid().ToString("N");

        static bool Check(string binding, string member)
        {
            MainThreadCheck.Check(binding);
            if (Compat.EditorAnalyticsSettingsMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorAnalyticsSessionInfo." + member);
            return false;
        }

        public static long id => Check("get_id", nameof(id)) ? s_Id : 0;
        public static long sessionCount => Check("get_sessionCount", nameof(sessionCount)) ? 1 : 0;
        public static long elapsedTime => Check("get_elapsedTime", nameof(elapsedTime)) ? s_Elapsed.ElapsedMilliseconds : 0;
        public static long focusedElapsedTime => Check("get_focusedElapsedTime", nameof(focusedElapsedTime)) ? s_Elapsed.ElapsedMilliseconds : 0;
        public static long playbackElapsedTime => Check("get_playbackElapsedTime", nameof(playbackElapsedTime)) ? (EditorSession.IsPlaying ? s_Elapsed.ElapsedMilliseconds : 0) : 0;
        public static long activeElapsedTime => Check("get_activeElapsedTime", nameof(activeElapsedTime)) ? s_Elapsed.ElapsedMilliseconds : 0;
        public static string userId => Check("get_userId", nameof(userId)) ? s_UserId : null;
    }

    /// <summary>
    /// The cloud identity: nobody is signed in (Unbound does not log in to Unity's services).
    /// </summary>
    [Unbound.EditorFaithful("as the Editor with nobody signed in (measured: tests/projects/editor cloud.*, tests/projects/xrservices uc.*)")]
    public partial class CloudProjectSettings
    {
        public static string userId => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetUserId() : "";
        public static string userName => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetUserName() : "anonymous";
        public static string accessToken => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetAccessToken() : "";
        // Without a signed-in user the Editor reports no project identity, whatever
        // ProjectSettings.asset says (measured).
        public static string projectId => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetProjectGUID() : "";
        public static string projectName => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetProjectName() : "";
        public static string organizationId => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetOrganizationId() : "";
        public static string organizationName => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetOrganizationName() : "";
        public static string organizationKey => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetOrganizationForeignKey() : "";
        public static CoppaCompliance coppaCompliance => Compat.EditorUnityConnectMeasured ? UnityEditor.Connect.UnityConnect.instance.GetProjectInfo().COPPA : CoppaCompliance.CoppaUndefined;
        public static bool projectBound => Compat.EditorUnityConnectMeasured && UnityEditor.Connect.UnityConnect.instance.GetProjectInfo().projectBound;

        public static void RefreshAccessToken(Action<bool> refresh) => refresh?.Invoke(false);

        public static void ShowLogin() { }
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed partial class LocalizationAttribute : Attribute
    {
        readonly string m_LocGroupName;

        internal string locGroupName
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.LocalizationAttribute.locGroupName");
                    return null;
                }
                return m_LocGroupName;
            }
        }

        public LocalizationAttribute(string locGroupName = null)
        {
            if (!Compat.EditorToolsManagerMeasured)
            {
                Stubs.NotImplemented("UnityEditor.LocalizationAttribute.ctor");
                return;
            }
            m_LocGroupName = locGroupName;
        }
    }

    /// <summary>The Editor's localization: Unbound's Editor speaks English, the language package
    /// strings are written in.</summary>
    public static partial class L10n
    {
        readonly struct LocKey : IEquatable<LocKey>
        {
            public readonly string defaultString;
            public readonly string groupName;

            public LocKey(string text, string group)
            {
                defaultString = text ?? string.Empty;
                groupName = group ?? string.Empty;
            }

            public bool Equals(LocKey other) => defaultString == other.defaultString && groupName == other.groupName;
            public override bool Equals(object obj) => obj is LocKey other && Equals(other);
            public override int GetHashCode() => unchecked((defaultString.GetHashCode() * 397) ^ groupName.GetHashCode());
        }

        static readonly object s_Lock = new object();
        static readonly Dictionary<Assembly, string> s_GroupNames = new Dictionary<Assembly, string>(128);
        static readonly Dictionary<LocKey, string> s_LocalizedStringCache = new Dictionary<LocKey, string>();

        static bool ToolsManagerMeasured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.L10n." + member);
            return false;
        }

        internal static void ClearCache()
        {
            if (!ToolsManagerMeasured(nameof(ClearCache))) return;
            lock (s_Lock)
                s_LocalizedStringCache.Clear();
        }

        internal static void ClearDomainCaches()
        {
            lock (s_Lock)
            {
                s_GroupNames.Clear();
                s_LocalizedStringCache.Clear();
            }
            s_HasLocalizationAttribute.Clear();
        }

        internal static string GetGroupName(Assembly assembly)
        {
            if (!ToolsManagerMeasured(nameof(GetGroupName))) return null;
            if (assembly == null) return null;
            lock (s_Lock)
            {
                if (!s_GroupNames.TryGetValue(assembly, out var name))
                {
                    var attrs = assembly.GetCustomAttributes(typeof(LocalizationAttribute), true);
                    if (attrs.Length > 0 && attrs[0] is LocalizationAttribute locAttr)
                        name = locAttr.locGroupName ?? assembly.GetName().Name;
                    s_GroupNames[assembly] = name;
                }
                return name;
            }
        }

        public static string Tr(string str)
        {
            LocalizationDatabase.CheckLanguagePacks();
            return str;
        }

        internal static string Tr(string str, object context)
        {
            if (!ToolsManagerMeasured(nameof(Tr))) return null;
            return Tr(str, context?.GetType().Assembly);
        }

        internal static string Tr(string str, Assembly groupAssembly)
        {
            if (!ToolsManagerMeasured(nameof(Tr))) return null;
            if (!LocalizationDatabase.enableEditorLocalization)
                return str;
            if (string.IsNullOrEmpty(str))
                return str;
            lock (s_Lock)
            {
                var groupName = GetGroupName(groupAssembly);
                var key = new LocKey(str, groupName);
                if (s_LocalizedStringCache.TryGetValue(key, out var localized))
                    return localized;
                LocalizationDatabase.CheckLanguagePacks();
                s_LocalizedStringCache[key] = str;
                return str;
            }
        }

        public static string[] Tr(string[] str_list)
        {
            var result = new string[str_list.Length];
            for (int i = 0; i < result.Length; i++) result[i] = Tr(str_list[i]);
            return result;
        }

        public static string Tr(string str, string groupName)
        {
            LocalizationDatabase.CheckLanguagePacks();
            return str;
        }

        public static string TrPath(string path)
        {
            LocalizationDatabase.CheckLanguagePacks();
            return path;
        }

        static bool GuiHelpersMeasured(string member)
        {
            if (Compat.EditorGuiHelpersMeasured) return true;
            Stubs.NotImplemented("UnityEditor.L10n." + member);
            return false;
        }

        static readonly ConcurrentDictionary<Assembly, bool> s_HasLocalizationAttribute = new();

        static bool HasLocalizationAttribute(Assembly assembly) =>
            assembly != null && s_HasLocalizationAttribute.GetOrAdd(assembly, static asm =>
            {
                foreach (var data in asm.GetCustomAttributesData())
                {
                    if (data.AttributeType.FullName == "UnityEditor.LocalizationAttribute")
                        return true;
                }
                return false;
            });

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContent(string text, string tooltip = null, Texture icon = null)
        {
            if (!GuiHelpersMeasured(nameof(TextContent))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { tooltip = tooltip ?? "", image = icon };
            return EditorGUIUtility.TrTextContent(text, tooltip, icon);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContent(string text, string tooltip, string iconName)
        {
            if (!GuiHelpersMeasured(nameof(TextContent))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { tooltip = tooltip ?? "", image = EditorGUIUtility.LoadIconRequired(iconName) };
            return EditorGUIUtility.TrTextContent(text, tooltip, iconName);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContent(string text, Texture icon)
        {
            if (!GuiHelpersMeasured(nameof(TextContent))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { image = icon };
            return EditorGUIUtility.TrTextContentWithIcon(text, icon);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContentWithIcon(string text, Texture icon)
        {
            if (!GuiHelpersMeasured(nameof(TextContentWithIcon))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { image = icon };
            return EditorGUIUtility.TrTextContentWithIcon(text, icon);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContentWithIcon(string text, string iconName)
        {
            if (!GuiHelpersMeasured(nameof(TextContentWithIcon))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { image = EditorGUIUtility.LoadIconRequired(iconName) };
            return EditorGUIUtility.TextContentWithIcon(text, iconName);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContentWithIcon(string text, string tooltip, string iconName)
        {
            if (!GuiHelpersMeasured(nameof(TextContentWithIcon))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { tooltip = tooltip ?? "", image = EditorGUIUtility.LoadIconRequired(iconName) };
            return EditorGUIUtility.TrTextContentWithIcon(text, tooltip, iconName);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContentWithIcon(string text, string tooltip, Texture icon)
        {
            if (!GuiHelpersMeasured(nameof(TextContentWithIcon))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { tooltip = tooltip ?? "", image = icon };
            return EditorGUIUtility.TrTextContentWithIcon(text, tooltip, icon);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContentWithIcon(string text, string tooltip, MessageType messageType)
        {
            if (!GuiHelpersMeasured(nameof(TextContentWithIcon))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { tooltip = tooltip ?? "", image = EditorGUIUtility.GetHelpIcon(messageType) };
            return EditorGUIUtility.TrTextContentWithIcon(text, tooltip, messageType);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TextContentWithIcon(string text, MessageType messageType)
        {
            if (!GuiHelpersMeasured(nameof(TextContentWithIcon))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent(text ?? "") { image = EditorGUIUtility.GetHelpIcon(messageType) };
            return EditorGUIUtility.TrTextContentWithIcon(text, messageType);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent IconContent(string iconName, string tooltip = null)
        {
            if (!GuiHelpersMeasured(nameof(IconContent))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent { tooltip = tooltip ?? "", image = EditorGUIUtility.LoadIconRequired(iconName) };
            return EditorGUIUtility.TrIconContent(iconName, tooltip);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent IconContent(Texture icon, string tooltip = null)
        {
            if (!GuiHelpersMeasured(nameof(IconContent))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return new GUIContent { tooltip = tooltip ?? "", image = icon };
            return EditorGUIUtility.TrIconContent(icon, tooltip);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent TempContent(string t)
        {
            if (!GuiHelpersMeasured(nameof(TempContent))) return default;
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
                return EditorGUIUtility.TrTempContent(t ?? "");
            return EditorGUIUtility.TrTempContent(t);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent[] TempContent(string[] texts)
        {
            if (!GuiHelpersMeasured(nameof(TempContent))) return Array.Empty<GUIContent>();
            if (LocalizationDatabase.enableEditorLocalization && HasLocalizationAttribute(Assembly.GetCallingAssembly()))
            {
                var result = new GUIContent[texts.Length];
                for (int i = 0; i < texts.Length; i++) result[i] = new GUIContent(texts[i] ?? "");
                return result;
            }
            return EditorGUIUtility.TrTempContent(texts);
        }

        // Unity 6000.0.71f1 (tests/projects/editorguihelpers): preserves tooltips when localization is off
        // or the calling assembly carries [Localization], else forwards to TempContent(texts).
        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static GUIContent[] TempContent(string[] texts, string[] tooltips)
        {
            if (!GuiHelpersMeasured(nameof(TempContent))) return Array.Empty<GUIContent>();
            if (!LocalizationDatabase.enableEditorLocalization)
                return EditorGUIUtility.TrTempContent(texts, tooltips);
            if (HasLocalizationAttribute(Assembly.GetCallingAssembly()))
            {
                var result = new GUIContent[texts.Length];
                for (int i = 0; i < texts.Length; i++) result[i] = new GUIContent(texts[i] ?? "", tooltips[i] ?? "");
                return result;
            }
            return EditorGUIUtility.TrTempContent(texts);
        }
    }

    public sealed partial class EditorApplication
    {
        /// <summary>The project was not just created from a template.</summary>
        [Unbound.EditorFaithful("measured: tests/projects/editor env.isCreateFromTemplate")]
        public static bool isCreateFromTemplate => false;
    }

    public sealed partial class AssetDatabase
    {
        /// <summary>Imports run in the Editor's own process: there are no import workers.</summary>
        [Unbound.EditorFaithful("measured: tests/projects/editor env.importWorker")]
        public static bool IsAssetImportWorkerProcess() => false;
    }
}

namespace UnityEditor.Analytics
{
    public static partial class AnalyticsSettings
    {
        public static bool enabled
        {
            get => ReadSettings(nameof(enabled)) && EditorServiceSettings.Configured;
            set => WriteSectionBool(nameof(enabled), "UnityAnalyticsSettings", "m_Enabled",
                ref EditorServiceSettings.Configured, value);
        }

        public static bool testMode
        {
            get => ReadSettings(nameof(testMode)) && EditorServiceSettings.AnalyticsTestMode;
            set => WriteSectionBool(nameof(testMode), "UnityAnalyticsSettings", "m_TestMode",
                ref EditorServiceSettings.AnalyticsTestMode, value);
        }

        public static bool initializeOnStartup
        {
            get => ReadSettings(nameof(initializeOnStartup)) && EditorServiceSettings.AnalyticsInitializeOnStartup;
            set => WriteSectionBool(nameof(initializeOnStartup), "UnityAnalyticsSettings", "m_InitializeOnStartup",
                ref EditorServiceSettings.AnalyticsInitializeOnStartup, value, defaultValue: true);
        }

        public static bool packageRequiringCoreStatsPresent
        {
            get => ReadSettings(nameof(packageRequiringCoreStatsPresent)) && EditorServiceSettings.PackageRequiringCoreStatsPresent;
            set => WriteSectionBool(nameof(packageRequiringCoreStatsPresent), "UnityAnalyticsSettings", "m_PackageRequiringCoreStatsPresent",
                ref EditorServiceSettings.PackageRequiringCoreStatsPresent, value);
        }

        public static string eventUrl
        {
            get => ReadSettings(nameof(eventUrl)) ? EditorServiceSettings.EventUrl : null;
            set => WriteRootString(nameof(eventUrl), "m_EventUrl", ref EditorServiceSettings.EventUrl,
                value ?? "", EditorServiceSettings.DefaultEventUrl);
        }

        public static string configUrl
        {
            get => ReadSettings(nameof(configUrl)) ? EditorServiceSettings.ConfigUrl : null;
            set => WriteRootString(nameof(configUrl), "m_ConfigUrl", ref EditorServiceSettings.ConfigUrl,
                value ?? "", EditorServiceSettings.DefaultConfigUrl);
        }

        public static string dashboardUrl
        {
            get => ReadSettings(nameof(dashboardUrl)) ? EditorServiceSettings.DashboardUrl : null;
            set => WriteRootString(nameof(dashboardUrl), "m_DashboardUrl", ref EditorServiceSettings.DashboardUrl,
                value ?? "", EditorServiceSettings.DefaultDashboardUrl);
        }

        internal static bool enabledForPlatform =>
            ReadSettings(nameof(enabledForPlatform), forBuild: true) && EditorServiceSettings.Configured;

        public static bool deviceStatsEnabledInBuild => hasCoreStatsInBuild;

        internal static bool hasCoreStatsInBuild =>
            ReadSettings(nameof(hasCoreStatsInBuild), forBuild: true) && EditorServiceSettings.CoreStatsRequested;

        internal static bool ReadSettings(string member, bool forBuild = false, string typeName = "UnityEditor.Analytics.AnalyticsSettings")
        {
            if (Compat.EditorAnalyticsSettingsMeasured && (!forBuild || Compat.EditorAnalyticsBuildTargetMeasured((int)EditorUserBuildSettings.activeBuildTarget)))
            {
                EditorServiceSettings.Ensure();
                return true;
            }
            Stubs.NotImplemented(typeName + "." + member);
            return false;
        }

        internal static void WriteSectionBool(string member, string section, string field, ref bool target, bool value,
            bool defaultValue = false, string typeName = "UnityEditor.Analytics.AnalyticsSettings")
        {
            if (!ReadSettings(member, typeName: typeName)) return;
            var existingBody = SettingsAssets.ReadBody("UnityConnectSettings");
            bool assetMatches = existingBody == null
                || (existingBody.Get(section)?.ToNode().Bool(field, defaultValue) ?? defaultValue) == value;
            if (target == value && assetMatches)
                return;
            if (EditorSession.IsPlaying)
                Stubs.Ignored(typeName + "." + member, existingBody != null
                    ? "Play-mode persistence of UnityConnectSettings is unmeasured; edit reverts on Play-mode exit"
                    : "Play-mode persistence of UnityConnectSettings is unmeasured; no UnityConnectSettings.asset exists to revert");
            target = value;
            if (existingBody != null)
            {
                SettingsAssets.Edit("UnityConnectSettings", body =>
                {
                    var node = body.Get(section);
                    if (node == null)
                    {
                        node = YText.Map();
                        body.Set(section, node);
                    }
                    node.Set(field, YText.Scalar(value ? "1" : "0"));
                });
            }
        }

        static void WriteRootString(string member, string field, ref string target, string value, string defaultValue)
        {
            if (!ReadSettings(member)) return;
            var existingBody = SettingsAssets.ReadBody("UnityConnectSettings");
            bool assetMatches = existingBody == null
                || string.Equals(existingBody.ToNode().Str(field, defaultValue), value, StringComparison.Ordinal);
            if (string.Equals(target, value, StringComparison.Ordinal) && assetMatches)
                return;
            if (EditorSession.IsPlaying)
                Stubs.Ignored("UnityEditor.Analytics.AnalyticsSettings." + member, existingBody != null
                    ? "Play-mode persistence of UnityConnectSettings is unmeasured; edit reverts on Play-mode exit"
                    : "Play-mode persistence of UnityConnectSettings is unmeasured; no UnityConnectSettings.asset exists to revert");
            target = value;
            if (existingBody != null)
                SettingsAssets.Edit("UnityConnectSettings", body => body.Set(field, YText.Scalar(UnityYamlWriter.Scalar(value))));
        }
    }

    public static partial class PerformanceReportingSettings
    {
        public static bool enabled
        {
            get => AnalyticsSettings.ReadSettings(nameof(enabled), typeName: "UnityEditor.Analytics.PerformanceReportingSettings")
                && EditorServiceSettings.PerformanceReportingEnabled;
            set => AnalyticsSettings.WriteSectionBool(nameof(enabled), "PerformanceReportingSettings", "m_Enabled",
                ref EditorServiceSettings.PerformanceReportingEnabled, value,
                typeName: "UnityEditor.Analytics.PerformanceReportingSettings");
        }
    }
}

namespace UnityEditor.MPE
{
    /// <summary>The Editor runs as the main process; no secondary processes are launched.</summary>
    [Unbound.EditorFaithful("the Editor's main process, no secondary processes (measured: tests/projects/editor env.processLevel)")]
    public partial class ProcessService
    {
        public static ProcessLevel level => ProcessLevel.Main;

        public static string roleName => "";

        /// <summary>False, also once the channel service runs (tests/projects/editorchannels mpe.process.*).</summary>
        public static bool IsChannelServiceStarted() => false;

        public static string ReadParameter(string paramName) => "";

        public static bool HasCapability(string capName) => false;
    }
}

namespace UnityEditor.Rendering.Analytics
{
    /// <summary>
    /// Lifetime analytics for graphics Editor windows (Unity 6000.0, measured in
    /// tests/projects/hdrreadbacksrp). Tracks open window metadata in memory and forwards
    /// through <see cref="EditorAnalytics.SendAnalytic"/> without network transmission.
    /// </summary>
    public partial class GraphicsToolLifetimeAnalytic
    {
        static readonly Dictionary<Type, WindowOpenedMetadata> s_WindowOpenedMetadata = new Dictionary<Type, WindowOpenedMetadata>();

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null || s_WindowOpenedMetadata.Count == 0) return;
            List<Type> remove = null;
            foreach (var key in s_WindowOpenedMetadata.Keys)
            {
                if (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(key.Assembly) == oldContext)
                {
                    remove ??= new List<Type>();
                    remove.Add(key);
                }
            }
            if (remove != null)
                foreach (var key in remove) s_WindowOpenedMetadata.Remove(key);
        }

        static bool IsInternalAssembly(Type type)
        {
            if (type.Assembly == typeof(EditorWindow).Assembly)
            {
                var ns = type.Namespace;
                if (ns != null && (ns.StartsWith("UnityEditor", StringComparison.Ordinal) || ns.StartsWith("Unity.", StringComparison.Ordinal)))
                    return true;
            }
            var assemblyName = type.Assembly.FullName;
            return assemblyName != null && (
                assemblyName.StartsWith("UnityEditor.", StringComparison.InvariantCultureIgnoreCase) ||
                assemblyName.StartsWith("Unity.", StringComparison.InvariantCultureIgnoreCase));
        }

        static List<string> GatherCurrentlyOpenWindowNames(Type editorWindowType)
        {
            var openWindows = Resources.FindObjectsOfTypeAll(typeof(EditorWindow));
            var openWindowNames = new List<string>(openWindows.Length);
            foreach (var w in openWindows)
            {
                var currentWindowType = w.GetType();
                if (IsInternalAssembly(currentWindowType) && currentWindowType != editorWindowType)
                    openWindowNames.Add((w as EditorWindow).titleContent.text);
            }
            return openWindowNames;
        }

        static string[] UnionWithoutLinq(List<string> a, List<string> b)
        {
            var aAndB = new HashSet<string>(a);
            aAndB.UnionWith(b);
            var aAndBArray = new string[aAndB.Count];
            aAndB.CopyTo(aAndBArray);
            return aAndBArray;
        }

        public GraphicsToolLifetimeAnalytic()
        {
            if (!Compat.HdrReadbackSrpMeasured) Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.ctor");
        }

        [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
        public static void WindowOpened<T>() where T : EditorWindow
        {
            if (!Compat.HdrReadbackSrpMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.WindowOpened");
                return;
            }
            if (!s_WindowOpenedMetadata.TryGetValue(typeof(T), out _))
            {
                var metadata = new WindowOpenedMetadata
                {
                    editorWindowType = typeof(T),
                    openEditorWindows = GatherCurrentlyOpenWindowNames(typeof(T)),
                    openedTime = DateTime.Now,
                };
                s_WindowOpenedMetadata.Add(typeof(T), metadata);
            }
        }

        [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
        public static void WindowClosed<T>() where T : EditorWindow
        {
            if (!Compat.HdrReadbackSrpMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.WindowClosed");
                return;
            }
            if (s_WindowOpenedMetadata.TryGetValue(typeof(T), out var metadata))
            {
                EditorAnalytics.SendAnalytic(new Analytic(metadata));
                s_WindowOpenedMetadata.Remove(typeof(T));
            }
        }

        internal partial struct WindowOpenedMetadata
        {
            public Type editorWindowType;
            public List<string> openEditorWindows;
            public DateTime openedTime;
        }

        [AnalyticInfo(eventName: "uGraphicsToolLifetimeAnalytic", vendorKey: "unity.graphics", version: 2, maxEventsPerHour: 100, maxNumberOfElements: 1000)]
        internal partial class Analytic : IAnalytic
        {
            [Serializable]
            class Data : IAnalytic.IData
            {
                public string window_id;
                public int seconds_opened;
                public string[] other_open_windows;
            }

            readonly Data m_Data;

            public Analytic(WindowOpenedMetadata windowOpenedMetadata)
            {
                if (!Compat.HdrReadbackSrpMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.Analytic.ctor");
                    return;
                }
                var currentlyOpenEditorWindows = GatherCurrentlyOpenWindowNames(windowOpenedMetadata.editorWindowType);
                var elapsed = DateTime.Now - windowOpenedMetadata.openedTime;
                m_Data = new Data
                {
                    window_id = windowOpenedMetadata.editorWindowType.Name,
                    seconds_opened = elapsed.Seconds,
                    other_open_windows = UnionWithoutLinq(currentlyOpenEditorWindows, windowOpenedMetadata.openEditorWindows),
                };
            }

            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            public bool TryGatherData(out IAnalytic.IData data, out Exception error)
            {
                if (!Compat.HdrReadbackSrpMeasured)
                {
                    data = default;
                    error = default;
                    Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.Analytic.TryGatherData");
                    return false;
                }
                data = m_Data;
                error = null;
                return true;
            }
        }
    }

    /// <summary>
    /// Usage action analytics for graphics Editor windows (Unity 6000.0, measured in
    /// tests/projects/hdrreadbacksrp). Unbound forwards through
    /// <see cref="EditorAnalytics.SendAnalytic"/> without network transmission.
    /// </summary>
    public partial class GraphicsToolUsageAnalytic
    {
        public GraphicsToolUsageAnalytic()
        {
            if (!Compat.HdrReadbackSrpMeasured) Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolUsageAnalytic.ctor");
        }

        [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
        public static void ActionPerformed<T>(string action, string[] context) where T : EditorWindow
        {
            if (!Compat.HdrReadbackSrpMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolUsageAnalytic.ActionPerformed");
                return;
            }
            if (string.IsNullOrEmpty(action))
                return;
            EditorAnalytics.SendAnalytic(new Analytic<T>(action, context));
        }

        [AnalyticInfo(eventName: "uGraphicsToolUsageAnalytic", vendorKey: "unity.graphics", version: 1, maxEventsPerHour: 100, maxNumberOfElements: 1000)]
        internal partial class Analytic<T> : IAnalytic
        {
            [Serializable]
            class Data : IAnalytic.IData
            {
                public string window_id;
                public string action;
                public string[] context;
            }

            readonly Data m_Data;

            public Analytic(string action, string[] context)
            {
                if (!Compat.HdrReadbackSrpMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolUsageAnalytic.Analytic<T>.ctor");
                    return;
                }
                m_Data = new Data
                {
                    window_id = typeof(T).Name,
                    action = action,
                    context = context,
                };
            }

            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            public bool TryGatherData(out IAnalytic.IData data, out Exception error)
            {
                if (!Compat.HdrReadbackSrpMeasured)
                {
                    data = default;
                    error = default;
                    Stubs.NotImplemented("UnityEditor.Rendering.Analytics.GraphicsToolUsageAnalytic.Analytic<T>.TryGatherData");
                    return false;
                }
                data = m_Data;
                error = null;
                return true;
            }
        }
    }
}
