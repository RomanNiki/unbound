using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;

namespace Unbound.Runtime
{
    // Service configuration is read once from the project's settings, without contacting a service.
    // The first read may come from any thread (event subscriptions have no thread check): it reads
    // under a lock and publishes the loaded flag after the values.
    internal static class EditorServiceSettings
    {
        internal const string DefaultEventUrl = "https://cdp.cloud.unity3d.com/v1/events";
        internal const string DefaultConfigUrl = "https://config.uca.cloud.unity3d.com";
        internal const string DefaultDashboardUrl = "https://dashboard.unity3d.com";

        static volatile bool s_Loaded;
        static readonly object s_Lock = new object();
        internal static bool Configured;
        internal static bool CoreStatsRequested;
        internal static bool PerformanceReportingEnabled;
        internal static bool CaptureExceptions;
        internal static bool CaptureEditorExceptions = true;
        internal static uint LogBufferSize = 10;
        internal static bool AnalyticsTestMode;
        internal static bool AnalyticsInitializeOnStartup = true;
        internal static bool PackageRequiringCoreStatsPresent;
        internal static string EventUrl = DefaultEventUrl;
        internal static string ConfigUrl = DefaultConfigUrl;
        internal static string DashboardUrl = DefaultDashboardUrl;

        internal static void Ensure()
        {
            if (s_Loaded) return;
            lock (s_Lock)
            {
                if (s_Loaded) return;
                try { Load(); }
                finally { s_Loaded = true; }
            }
        }

        internal static void Reset()
        {
            lock (s_Lock)
            {
                s_Loaded = false;
                Configured = false;
                CoreStatsRequested = false;
                PerformanceReportingEnabled = false;
                CaptureExceptions = false;
                CaptureEditorExceptions = true;
                LogBufferSize = 10;
                AnalyticsTestMode = false;
                AnalyticsInitializeOnStartup = true;
                PackageRequiringCoreStatsPresent = false;
                EventUrl = DefaultEventUrl;
                ConfigUrl = DefaultConfigUrl;
                DashboardUrl = DefaultDashboardUrl;
            }
        }

        internal static void Apply(YNode body)
        {
            if (body == null || !Compat.EditorAnalyticsSettingsMeasured) return;
            Ensure();
            lock (s_Lock)
            {
                // Live UnityConnectSettings edits update UnityAnalyticsSettings.m_Enabled without
                // recomputing CoreStatsRequested (measured: tests/projects/xrservices analytics.so.setTrue).
                var analytics = body.Get("UnityAnalyticsSettings");
                Configured = analytics?.Bool("m_Enabled") == true;
                AnalyticsTestMode = analytics?.Bool("m_TestMode") == true;
                AnalyticsInitializeOnStartup = analytics?.Bool("m_InitializeOnStartup", true) ?? true;
                PackageRequiringCoreStatsPresent = analytics?.Bool("m_PackageRequiringCoreStatsPresent") == true;
                PerformanceReportingEnabled = body.Get("PerformanceReportingSettings")?.Bool("m_Enabled") == true;
                if (body.Get("m_EventUrl") is YNode ev) EventUrl = ev.AsString();
                if (body.Get("m_ConfigUrl") is YNode cfg) ConfigUrl = cfg.AsString();
                if (body.Get("m_DashboardUrl") is YNode dash) DashboardUrl = dash.AsString();
            }
        }

        static void Load()
        {
            string path = Path.Combine(UnityEngine.ProjectInfo.ProjectPath, "ProjectSettings", "UnityConnectSettings.asset");
            if (!File.Exists(path)) return;
            if (Native.IsReady)
            {
                foreach (var doc in Native.LoadDocuments(path))
                {
                    if (doc.ClassId != 310) continue;
                    ReadBody(doc.Body);
                }
                return;
            }
            foreach (var doc in UnityYamlText.Parse(File.ReadAllText(path)))
            {
                if (doc.ClassId != 310 || doc.Body == null) continue;
                ReadBody(doc.Body.ToNode());
            }
        }

        static void ReadBody(YNode body)
        {
            var analytics = body.Get("UnityAnalyticsSettings");
            Configured = analytics?.Bool("m_Enabled") == true;
            AnalyticsTestMode = analytics?.Bool("m_TestMode") == true;
            AnalyticsInitializeOnStartup = analytics?.Bool("m_InitializeOnStartup", true) ?? true;
            PackageRequiringCoreStatsPresent = analytics?.Bool("m_PackageRequiringCoreStatsPresent") == true;
            PerformanceReportingEnabled = body.Get("PerformanceReportingSettings")?.Bool("m_Enabled") == true;
            EventUrl = body.Str("m_EventUrl", DefaultEventUrl);
            ConfigUrl = body.Str("m_ConfigUrl", DefaultConfigUrl);
            DashboardUrl = body.Str("m_DashboardUrl", DefaultDashboardUrl);
            var crash = body.Get("CrashReportingSettings");
            CoreStatsRequested = Configured
                || body.Get("UnityPurchasingSettings")?.Bool("m_Enabled") == true
                || body.Get("UnityAdsSettings")?.Bool("m_Enabled") == true
                || PerformanceReportingEnabled
                || crash?.Bool("m_EnableCloudDiagnosticsReporting") == true;
            if (crash == null)
            {
                CaptureExceptions = false;
                CaptureEditorExceptions = true;
                LogBufferSize = 10;
                return;
            }
            CaptureExceptions = crash.Bool("m_EnableCloudDiagnosticsReporting");
            CaptureEditorExceptions = crash.Bool("m_CaptureEditorExceptions", true);
            LogBufferSize = (uint)Math.Clamp(crash.Int("m_LogBufferSize", 10), 0, 50);
        }
    }
}

namespace UnityEngine.UnityConsent
{
    public enum ConsentStatus { Unspecified = 0, Granted = 1, Denied = 2 }

    public partial struct ConsentState
    {
        public ConsentStatus AdsIntent;
        public ConsentStatus AnalyticsIntent;
        public ConsentState() { AdsIntent = ConsentStatus.Unspecified; AnalyticsIntent = ConsentStatus.Unspecified; }
        public override string ToString() => $"AdsIntent: {AdsIntent}, AnalyticsIntent: {AnalyticsIntent}";
    }

    public static partial class EndUserConsent
    {
        internal const string PreferenceKey = "unity.end_user_consent";
        static bool s_Loaded;
        static ConsentState s_State;
        public static event Action<ConsentState> consentStateChanged;
        [Serializable] sealed class SavedState { public int AdsIntent; public int AnalyticsIntent; }

        /// <summary>Tolerantly reads stored consent JSON as Unity 6000.0.71f1 does
        /// (tests/projects/editorserviceslifecycle): malformed JSON and non-integer fields default
        /// to <see cref="ConsentStatus.Unspecified"/> without throwing or modifying preferences,
        /// while out-of-range integer values are preserved verbatim.</summary>
        static ConsentState ParseSavedConsent(string saved)
        {
            if (string.IsNullOrEmpty(saved)) return default;
            if (!Compat.OfflineLegacyAnalyticsMeasured)
            {
                var legacy = JsonUtility.FromJson<SavedState>(saved);
                return legacy == null ? default : new ConsentState { AdsIntent = (ConsentStatus)legacy.AdsIntent, AnalyticsIntent = (ConsentStatus)legacy.AnalyticsIntent };
            }
            try
            {
                using var doc = JsonDocument.Parse(saved);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return default;
                int ads = 0;
                int analytics = 0;
                if (doc.RootElement.TryGetProperty("AdsIntent", out var adsProp)
                    && adsProp.ValueKind == JsonValueKind.Number
                    && adsProp.TryGetInt32(out int parsedAds))
                    ads = parsedAds;
                if (doc.RootElement.TryGetProperty("AnalyticsIntent", out var analyticsProp)
                    && analyticsProp.ValueKind == JsonValueKind.Number
                    && analyticsProp.TryGetInt32(out int parsedAnalytics))
                    analytics = parsedAnalytics;
                return new ConsentState { AdsIntent = (ConsentStatus)ads, AnalyticsIntent = (ConsentStatus)analytics };
            }
            catch (JsonException)
            {
                return default;
            }
        }

        public static ConsentState GetConsentState()
        {
            MainThreadCheck.Check("GetConsentState");
            if (!s_Loaded)
            {
                string saved = PlayerPrefs.GetString(PreferenceKey);
                s_State = ParseSavedConsent(saved);
                s_Loaded = true;
            }
            return s_State;
        }

        public static void SetConsentState(ConsentState consentState)
        {
            MainThreadCheck.Check("SetConsentState");
            var old = GetConsentState();
            if (old.AdsIntent == consentState.AdsIntent && old.AnalyticsIntent == consentState.AnalyticsIntent) return;
            s_State = consentState;
            PlayerPrefs.SetString(PreferenceKey, JsonUtility.ToJson(new SavedState { AdsIntent = (int)consentState.AdsIntent, AnalyticsIntent = (int)consentState.AnalyticsIntent }));
            consentStateChanged?.Invoke(s_State);
        }
    }
}

namespace UnityEngine.Identifiers
{
    public static partial class Identifiers
    {
        internal const string PreferenceKey = "unity_connect.installation_id";
        static string s_Id;

        /// <summary>Play mode ensures the installation identifier exists in preferences before
        /// user scripts run (matches the Unity 6000.0.71f1 Editor, tests/projects/editorserviceslifecycle).</summary>
        internal static void BeginPlayMode()
        {
            if (!Compat.OfflineLegacyAnalyticsMeasured) return;
            if (!string.IsNullOrEmpty(s_Id)) return;
            s_Id = PlayerPrefs.GetString(PreferenceKey);
            if (string.IsNullOrEmpty(s_Id))
            {
                s_Id = Guid.NewGuid().ToString("D");
                PlayerPrefs.SetString(PreferenceKey, s_Id);
            }
        }

        public static string installationId
        {
            get
            {
                MainThreadCheck.Check("GetInstallationId");
                if (s_Id != null) return s_Id;
                string saved = PlayerPrefs.GetString(PreferenceKey);
                if (!string.IsNullOrEmpty(saved))
                    return s_Id = saved;
                if (Compat.OfflineLegacyAnalyticsMeasured && !Application.IsPlayingRuntime)
                    return "";
                s_Id = Guid.NewGuid().ToString("D");
                PlayerPrefs.SetString(PreferenceKey, s_Id);
                return s_Id;
            }
        }
    }
}

namespace UnityEngine.CrashReportHandler
{
    public partial class CrashReportHandler
    {
        const int MaxMetadataKeyBytes = 255;
        const int MaxMetadataValueBytes = 1024;
        const int MaxMetadataEntries = 64;
        const uint MaxLogBufferSize = 50;
        static readonly Dictionary<string, string> s_Metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        static bool? s_Capture;
        static uint? s_LogBuffer;
        private CrashReportHandler() { }

        /// <summary>Entering Play mode resets <see cref="enableCaptureExceptions"/> and
        /// <see cref="logBufferSize"/> to project settings while keeping user metadata
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/editorserviceslifecycle).</summary>
        internal static void BeginPlayMode()
        {
            if (!Compat.OfflineLegacyAnalyticsMeasured) return;
            s_Capture = null;
            s_LogBuffer = null;
        }

        public static bool enableCaptureExceptions
        {
            get
            {
                MainThreadCheck.Check("get_enableCaptureExceptions");
                EditorServiceSettings.Ensure();
                bool value = s_Capture ?? EditorServiceSettings.CaptureExceptions;
                return Compat.OfflineLegacyAnalyticsMeasured ? value && EditorServiceSettings.CaptureEditorExceptions : value;
            }
            set
            {
                MainThreadCheck.Check("set_enableCaptureExceptions");
                if (Compat.OfflineLegacyAnalyticsMeasured)
                {
                    EditorServiceSettings.Ensure();
                    s_Capture = value && EditorServiceSettings.CaptureEditorExceptions;
                }
                else
                {
                    s_Capture = value;
                }
            }
        }
        public static uint logBufferSize
        {
            get { MainThreadCheck.Check("get_logBufferSize"); EditorServiceSettings.Ensure(); return s_LogBuffer ?? EditorServiceSettings.LogBufferSize; }
            set
            {
                MainThreadCheck.Check("set_logBufferSize");
                if (value > MaxLogBufferSize) throw new ArgumentException("logBufferSize must be less than or equal to 50");
                s_LogBuffer = value;
            }
        }
        static string Key(string key)
        {
            key ??= "";
            if (Encoding.UTF8.GetByteCount(key) > MaxMetadataKeyBytes)
                throw new ArgumentException("Length of 'key' must be less than or equal to 255");
            return key;
        }
        public static string GetUserMetadata(string key)
        {
            MainThreadCheck.Check("GetUserMetadata");
            return s_Metadata.TryGetValue(Key(key), out var value) ? value : null;
        }
        public static void SetUserMetadata(string key, string value)
        {
            MainThreadCheck.Check("SetUserMetadata");
            key = Key(key);
            if (Compat.OfflineLegacyAnalyticsMeasured)
            {
                if (s_Metadata.Count >= MaxMetadataEntries)
                    throw new ArgumentException("Number of metadata entries may not exceed 64");
                if (value != null && Encoding.UTF8.GetByteCount(value) > MaxMetadataValueBytes)
                    throw new ArgumentException("Length of 'value' must be less than or equal to 1024");
            }
            if (value == null) s_Metadata.Remove(key);
            else s_Metadata[key] = value;
        }
    }
}

namespace UnityEngine.Analytics
{
    [Flags]
    public enum AnalyticsEventPriority
    {
        FlushQueueFlag = 1,
        CacheImmediatelyFlag = 2,
        AllowInStopModeFlag = 4,
        SendImmediateFlag = 8,
        NoCachingFlag = 16,
        NoRetryFlag = 32,
        NormalPriorityEvent = 0,
        NormalPriorityEvent_WithCaching = 2,
        NormalPriorityEvent_NoRetryNoCaching = 48,
        HighPriorityEvent = 1,
        HighPriorityEvent_InStopMode = 5,
        HighestPriorityEvent = 9,
        HighestPriorityEvent_NoRetryNoCaching = 49,
    }

    public enum Gender
    {
        Male = 0,
        Female = 1,
        Unknown = 2,
    }

    public static partial class PerformanceReporting
    {
        static bool s_RuntimeEnabled = true;

        public static bool enabled
        {
            get
            {
                MainThreadCheck.Check("get_enabled");
                if (!Compat.OfflineLegacyAnalyticsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Analytics.PerformanceReporting.enabled");
                    return false;
                }
                EditorServiceSettings.Ensure();
                return s_RuntimeEnabled && (EditorServiceSettings.Configured || EditorServiceSettings.PerformanceReportingEnabled);
            }
            set
            {
                MainThreadCheck.Check("set_enabled");
                if (!Compat.OfflineLegacyAnalyticsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Analytics.PerformanceReporting.enabled");
                    return;
                }
                EditorServiceSettings.Ensure();
                if (EditorServiceSettings.Configured || EditorServiceSettings.PerformanceReportingEnabled)
                    s_RuntimeEnabled = value;
            }
        }

        public static long graphicsInitializationFinishTime
        {
            get
            {
                MainThreadCheck.Check("get_graphicsInitializationFinishTime");
                if (!Compat.OfflineLegacyAnalyticsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Analytics.PerformanceReporting.graphicsInitializationFinishTime");
                    return 0;
                }
                return 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public static partial class Analytics
    {
        // Limits measured on Unity 6000.0.71f1 (tests/projects/editorserviceslifecycle).
        const int MaxCustomEventNameBytes = 100;
        const int MaxCustomEventItems = 10;
        const int MaxCustomEventDataBytes = 500;
        const int MaxCustomEventsPerHour = 100;
        const long RateLimitWindowMs = 3_600_000L;

        sealed class RegisteredEvent
        {
            internal int MaxPerHour;
            internal bool Enabled = true;
            internal string EndPoint;
            internal AnalyticsEventPriority Priority;
            internal readonly Queue<long> TimestampsMs = new Queue<long>();
        }

        static readonly object s_EventLock = new object();
        static bool s_RuntimeEnabled = true;
        static bool s_DeviceStatsEnabled = true;
        static bool s_LimitUserTracking;
        static bool? s_InitializeOnStartup;
        static readonly HashSet<string> s_DisabledCustomEvents = new HashSet<string>(StringComparer.Ordinal);
        static readonly Queue<long> s_CustomEventTimestampsMs = new Queue<long>();
        static readonly Dictionary<(string Name, int Ver, string Prefix), RegisteredEvent> s_RegisteredEvents =
            new Dictionary<(string, int, string), RegisteredEvent>();

        static bool HasOfflineRuntimeState()
        {
            EditorServiceSettings.Ensure();
            if (!EditorServiceSettings.Configured) return false;
            if (Compat.OfflineLegacyAnalyticsMeasured && !UnityEditor.CloudProjectSettings.projectBound) return true;
            Stubs.NotImplemented("Analytics with Unity services enabled in project settings");
            return false;
        }

        static bool EnsureMeasured(string member)
        {
            if (Compat.OfflineLegacyAnalyticsMeasured) return true;
            Stubs.NotImplemented("UnityEngine.Analytics.Analytics." + member);
            return false;
        }

        static AnalyticsResult Result(string binding)
        {
            MainThreadCheck.Check(binding);
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            return s_RuntimeEnabled ? AnalyticsResult.Ok : AnalyticsResult.AnalyticsDisabled;
        }

        static bool TryConsumeRateLimit(Queue<long> timestamps, int maxPerHour)
        {
            if (maxPerHour < 0) return true;
            long now = Environment.TickCount64;
            while (timestamps.Count > 0 && now - timestamps.Peek() >= RateLimitWindowMs)
                timestamps.Dequeue();
            if (timestamps.Count >= maxPerHour)
                return false;
            timestamps.Enqueue(now);
            return true;
        }

        static int ParameterValueByteSize(object value, string preformatted = null)
        {
            if (preformatted != null) return Encoding.UTF8.GetByteCount(preformatted);
            if (value == null) return 4; // "null"
            switch (value)
            {
                case string s: return Encoding.UTF8.GetByteCount(s);
                case bool: return 1;
                case sbyte or byte or short or ushort or int or uint: return 4;
                case long or ulong or float or double or decimal: return 8;
                case char c:
                    Span<char> one = stackalloc char[1];
                    one[0] = c;
                    return Encoding.UTF8.GetByteCount(one);
                default: return Encoding.UTF8.GetByteCount(value.ToString() ?? "");
            }
        }

        static AnalyticsResult RecordCustomEvent(string customEventName, string binding, int itemCount, int dataBytes)
        {
            MainThreadCheck.Check(binding);
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            lock (s_EventLock)
            {
                if (s_DisabledCustomEvents.Contains(customEventName))
                    return AnalyticsResult.AnalyticsDisabled;
                if (Encoding.UTF8.GetByteCount(customEventName) > MaxCustomEventNameBytes)
                    return AnalyticsResult.SizeLimitReached;
                if (itemCount > MaxCustomEventItems)
                    return AnalyticsResult.TooManyItems;
                if (dataBytes > MaxCustomEventDataBytes)
                    return AnalyticsResult.SizeLimitReached;
                if (!TryConsumeRateLimit(s_CustomEventTimestampsMs, MaxCustomEventsPerHour))
                    return AnalyticsResult.TooManyRequests;
                return AnalyticsResult.Ok;
            }
        }

        public static bool initializeOnStartup
        {
            get
            {
                if (!EnsureMeasured(nameof(initializeOnStartup))) return false;
                MainThreadCheck.Check("get_initializeOnStartupInternal");
                EditorServiceSettings.Ensure();
                return s_InitializeOnStartup ?? EditorServiceSettings.AnalyticsInitializeOnStartup;
            }
            set
            {
                if (!EnsureMeasured(nameof(initializeOnStartup))) return;
                MainThreadCheck.Check("set_initializeOnStartupInternal");
                s_InitializeOnStartup = value;
            }
        }

        public static bool playerOptedOut
        {
            get
            {
                if (!EnsureMeasured(nameof(playerOptedOut))) return false;
                MainThreadCheck.Check("get_playerOptedOutInternal");
                return false;
            }
        }

        public static string eventUrl
        {
            get
            {
                if (!EnsureMeasured(nameof(eventUrl))) return default;
                MainThreadCheck.Check("get_eventUrlInternal");
                EditorServiceSettings.Ensure();
                return EditorServiceSettings.EventUrl;
            }
        }

        public static string configUrl
        {
            get
            {
                if (!EnsureMeasured(nameof(configUrl))) return default;
                MainThreadCheck.Check("get_configUrlInternal");
                EditorServiceSettings.Ensure();
                return EditorServiceSettings.ConfigUrl;
            }
        }

        public static string dashboardUrl
        {
            get
            {
                if (!EnsureMeasured(nameof(dashboardUrl))) return default;
                MainThreadCheck.Check("get_dashboardUrlInternal");
                EditorServiceSettings.Ensure();
                return EditorServiceSettings.DashboardUrl;
            }
        }

        public static bool limitUserTracking
        {
            get
            {
                if (!EnsureMeasured(nameof(limitUserTracking))) return false;
                MainThreadCheck.Check("get_limitUserTrackingInternal");
                return s_LimitUserTracking;
            }
            set
            {
                if (!EnsureMeasured(nameof(limitUserTracking))) return;
                MainThreadCheck.Check("set_limitUserTrackingInternal");
                s_LimitUserTracking = value;
            }
        }

        public static bool deviceStatsEnabled
        {
            get
            {
                if (!EnsureMeasured(nameof(deviceStatsEnabled))) return false;
                MainThreadCheck.Check("get_deviceStatsEnabledInternal");
                EditorServiceSettings.Ensure();
                return s_DeviceStatsEnabled && EditorServiceSettings.CoreStatsRequested;
            }
            set
            {
                if (!EnsureMeasured(nameof(deviceStatsEnabled))) return;
                MainThreadCheck.Check("set_deviceStatsEnabledInternal");
                s_DeviceStatsEnabled = value;
            }
        }

        public static bool enabled
        {
            get
            {
                MainThreadCheck.Check("get_enabledInternal");
                return HasOfflineRuntimeState() && s_RuntimeEnabled;
            }
            set
            {
                MainThreadCheck.Check("set_enabledInternal");
                if (HasOfflineRuntimeState()) s_RuntimeEnabled = value;
            }
        }

        internal static bool IsInitialized() => true;

        public static AnalyticsResult ResumeInitialization()
        {
            if (!EnsureMeasured(nameof(ResumeInitialization))) return default;
            return Result("ResumeInitializationInternal");
        }

        public static AnalyticsResult FlushEvents()
        {
            if (!EnsureMeasured(nameof(FlushEvents))) return default;
            MainThreadCheck.Check("FlushArchivedEvents");
            return HasOfflineRuntimeState() ? AnalyticsResult.Ok : AnalyticsResult.NotInitialized;
        }

        [Obsolete("SetUserId is no longer supported", true)]
        public static AnalyticsResult SetUserId(string userId)
        {
            if (!EnsureMeasured(nameof(SetUserId))) return default;
            if (string.IsNullOrEmpty(userId)) throw new ArgumentException("Cannot set userId to an empty or null string");
            return AnalyticsResult.InvalidData;
        }

        [Obsolete("SetUserGender is no longer supported", true)]
        public static AnalyticsResult SetUserGender(Gender gender)
        {
            if (!EnsureMeasured(nameof(SetUserGender))) return default;
            return AnalyticsResult.InvalidData;
        }

        [Obsolete("SetUserBirthYear is no longer supported", true)]
        public static AnalyticsResult SetUserBirthYear(int birthYear)
        {
            if (!EnsureMeasured(nameof(SetUserBirthYear))) return default;
            return AnalyticsResult.InvalidData;
        }

        static void EventName(string name)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("Cannot set custom event name to an empty or null string");
        }

        static void GenericEventName(string name)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("Cannot set event name to an empty or null string");
        }

        public static AnalyticsResult CustomEvent(string customEventName)
        {
            EventName(customEventName);
            return RecordCustomEvent(customEventName, "SendCustomEventName", 0, 0);
        }

        public static AnalyticsResult CustomEvent(string customEventName, Vector3 position)
        {
            EventName(customEventName);
            MainThreadCheck.Check("Internal_Create");
            Convert.ToDecimal(position.x); Convert.ToDecimal(position.y); Convert.ToDecimal(position.z);
            // Three keys ("x", "y", "z": 1 byte each) + three doubles (8 bytes each) = 27 bytes.
            return RecordCustomEvent(customEventName, "SendCustomEvent", 3, 27);
        }

        public static AnalyticsResult CustomEvent(string customEventName, IDictionary<string, object> eventData)
        {
            EventName(customEventName);
            if (eventData == null) return RecordCustomEvent(customEventName, "SendCustomEventName", 0, 0);
            MainThreadCheck.Check("Internal_Create");
            int items = 0;
            int dataBytes = 0;
            foreach (var pair in eventData)
            {
                object value = pair.Value;
                string formatted = null;
                if (value is float number) Convert.ToDecimal(number);
                else if (value != null && !(value is string))
                {
                    var type = value.GetType();
                    if (!type.IsValueType) throw new ArgumentException($"Invalid type: {type} passed");
                    if (!type.IsPrimitive && type != typeof(decimal)) formatted = value.ToString() ?? "";
                }
                items++;
                dataBytes += Encoding.UTF8.GetByteCount(pair.Key ?? "") + ParameterValueByteSize(value, formatted);
            }
            return RecordCustomEvent(customEventName, "SendCustomEvent", items, dataBytes);
        }

        public static AnalyticsResult EnableCustomEvent(string customEventName, bool enabled)
        {
            if (!EnsureMeasured(nameof(EnableCustomEvent))) return default;
            GenericEventName(customEventName);
            return EnableCustomEventWithLimit(customEventName, enabled);
        }

        public static AnalyticsResult IsCustomEventEnabled(string customEventName)
        {
            if (!EnsureMeasured(nameof(IsCustomEventEnabled))) return default;
            GenericEventName(customEventName);
            return IsCustomEventWithLimitEnabled(customEventName);
        }

        internal static AnalyticsResult EnableCustomEventWithLimit(string customEventName, bool enable)
        {
            if (!EnsureMeasured(nameof(EnableCustomEventWithLimit))) return default;
            MainThreadCheck.Check("EnableCustomEventWithLimit");
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            lock (s_EventLock)
            {
                if (enable) s_DisabledCustomEvents.Remove(customEventName);
                else s_DisabledCustomEvents.Add(customEventName);
            }
            return AnalyticsResult.Ok;
        }

        internal static AnalyticsResult IsCustomEventWithLimitEnabled(string customEventName)
        {
            if (!EnsureMeasured(nameof(IsCustomEventWithLimitEnabled))) return default;
            MainThreadCheck.Check("IsCustomEventWithLimitEnabled");
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            lock (s_EventLock)
                return s_DisabledCustomEvents.Contains(customEventName) ? AnalyticsResult.AnalyticsDisabled : AnalyticsResult.Ok;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static AnalyticsResult RegisterEvent(string eventName, int maxEventPerHour, int maxItems, string vendorKey = "", string prefix = "")
        {
            if (!EnsureMeasured(nameof(RegisterEvent))) return default;
            GenericEventName(eventName);
            return RegisterEventWithLimit(eventName, maxEventPerHour, maxItems, vendorKey, 1, prefix, Assembly.GetCallingAssembly().FullName, true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static AnalyticsResult RegisterEvent(string eventName, int maxEventPerHour, int maxItems, string vendorKey, int ver, string prefix = "")
        {
            if (!EnsureMeasured(nameof(RegisterEvent))) return default;
            GenericEventName(eventName);
            return RegisterEventWithLimit(eventName, maxEventPerHour, maxItems, vendorKey, ver, prefix, Assembly.GetCallingAssembly().FullName, true);
        }

        internal static AnalyticsResult RegisterEventWithLimit(string eventName, int maxEventPerHour, int maxItems, string vendorKey, int ver, string prefix, string assemblyInfo, bool notifyServer)
        {
            if (!EnsureMeasured(nameof(RegisterEventWithLimit))) return default;
            MainThreadCheck.Check("RegisterEventWithLimit");
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            if (string.IsNullOrEmpty(vendorKey) || !vendorKey.StartsWith("unity.", StringComparison.Ordinal))
                return AnalyticsResult.InvalidData;
            var key = (eventName, ver, prefix ?? "");
            lock (s_EventLock)
            {
                if (!s_RegisteredEvents.TryGetValue(key, out var entry))
                {
                    entry = new RegisteredEvent { MaxPerHour = maxEventPerHour };
                    s_RegisteredEvents[key] = entry;
                }
                else
                {
                    entry.MaxPerHour = maxEventPerHour;
                }
            }
            return AnalyticsResult.Ok;
        }

        internal static AnalyticsResult RegisterEventsWithLimit(string[] eventName, int maxEventPerHour, int maxItems, string vendorKey, int ver, string prefix, string assemblyInfo, bool notifyServer)
        {
            if (!EnsureMeasured(nameof(RegisterEventsWithLimit))) return default;
            MainThreadCheck.Check("RegisterEventsWithLimit");
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            if (eventName == null || eventName.Length == 0 || string.IsNullOrEmpty(vendorKey) || !vendorKey.StartsWith("unity.", StringComparison.Ordinal))
                return AnalyticsResult.InvalidData;
            foreach (var name in eventName)
            {
                if (string.IsNullOrEmpty(name)) return AnalyticsResult.InvalidData;
                var result = RegisterEventWithLimit(name, maxEventPerHour, maxItems, vendorKey, ver, prefix, assemblyInfo, notifyServer);
                if (result != AnalyticsResult.Ok) return result;
            }
            return AnalyticsResult.Ok;
        }

        public static AnalyticsResult SendEvent(string eventName, object parameters, int ver = 1, string prefix = "")
        {
            if (!EnsureMeasured(nameof(SendEvent))) return default;
            GenericEventName(eventName);
            if (parameters == null) throw new ArgumentException("Cannot set parameters to null");
            return SendEventWithLimit(eventName, parameters, ver, prefix);
        }

        internal static AnalyticsResult SendEventWithLimit(string eventName, object parameters, int ver, string prefix)
        {
            if (!EnsureMeasured(nameof(SendEventWithLimit))) return default;
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            var key = (eventName, ver, prefix ?? "");
            lock (s_EventLock)
            {
                if (!s_RegisteredEvents.TryGetValue(key, out var entry) || !entry.Enabled)
                    return AnalyticsResult.AnalyticsDisabled;
                if (!TryConsumeRateLimit(entry.TimestampsMs, entry.MaxPerHour))
                    return AnalyticsResult.TooManyRequests;
                return AnalyticsResult.Ok;
            }
        }

        internal static AnalyticsResult QueueEvent(string eventName, object parameters, int ver, string prefix)
        {
            if (!EnsureMeasured(nameof(QueueEvent))) return default;
            return SendEventWithLimit(eventName, parameters, ver, prefix);
        }

        public static AnalyticsResult SetEventEndPoint(string eventName, string endPoint, int ver = 1, string prefix = "")
        {
            if (!EnsureMeasured(nameof(SetEventEndPoint))) return default;
            GenericEventName(eventName);
            if (endPoint == null) throw new ArgumentException("Cannot set parameters to null");
            return SetEventWithLimitEndPoint(eventName, endPoint, ver, prefix);
        }

        internal static AnalyticsResult SetEventWithLimitEndPoint(string eventName, string endPoint, int ver, string prefix)
        {
            if (!EnsureMeasured(nameof(SetEventWithLimitEndPoint))) return default;
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            var key = (eventName, ver, prefix ?? "");
            lock (s_EventLock)
            {
                if (!s_RegisteredEvents.TryGetValue(key, out var entry))
                    return AnalyticsResult.AnalyticsDisabled;
                entry.EndPoint = endPoint;
                return AnalyticsResult.Ok;
            }
        }

        public static AnalyticsResult SetEventPriority(string eventName, AnalyticsEventPriority eventPriority, int ver = 1, string prefix = "")
        {
            if (!EnsureMeasured(nameof(SetEventPriority))) return default;
            GenericEventName(eventName);
            return SetEventWithLimitPriority(eventName, eventPriority, ver, prefix);
        }

        internal static AnalyticsResult SetEventWithLimitPriority(string eventName, AnalyticsEventPriority eventPriority, int ver, string prefix)
        {
            if (!EnsureMeasured(nameof(SetEventWithLimitPriority))) return default;
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            var key = (eventName, ver, prefix ?? "");
            lock (s_EventLock)
            {
                if (!s_RegisteredEvents.TryGetValue(key, out var entry))
                    return AnalyticsResult.AnalyticsDisabled;
                entry.Priority = eventPriority;
                return AnalyticsResult.Ok;
            }
        }

        public static AnalyticsResult EnableEvent(string eventName, bool enabled, int ver = 1, string prefix = "")
        {
            if (!EnsureMeasured(nameof(EnableEvent))) return default;
            GenericEventName(eventName);
            return EnableEventWithLimit(eventName, enabled, ver, prefix);
        }

        internal static AnalyticsResult EnableEventWithLimit(string eventName, bool enable, int ver, string prefix)
        {
            if (!EnsureMeasured(nameof(EnableEventWithLimit))) return default;
            MainThreadCheck.Check("EnableEventWithLimit");
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            var key = (eventName, ver, prefix ?? "");
            lock (s_EventLock)
            {
                if (!s_RegisteredEvents.TryGetValue(key, out var entry))
                    return AnalyticsResult.AnalyticsDisabled;
                entry.Enabled = enable;
                return AnalyticsResult.Ok;
            }
        }

        public static AnalyticsResult IsEventEnabled(string eventName, int ver = 1, string prefix = "")
        {
            if (!EnsureMeasured(nameof(IsEventEnabled))) return default;
            GenericEventName(eventName);
            return IsEventWithLimitEnabled(eventName, ver, prefix);
        }

        internal static AnalyticsResult IsEventWithLimitEnabled(string eventName, int ver, string prefix)
        {
            if (!EnsureMeasured(nameof(IsEventWithLimitEnabled))) return default;
            MainThreadCheck.Check("IsEventWithLimitEnabled");
            if (!HasOfflineRuntimeState()) return AnalyticsResult.NotInitialized;
            if (!s_RuntimeEnabled) return AnalyticsResult.AnalyticsDisabled;
            var key = (eventName, ver, prefix ?? "");
            lock (s_EventLock)
                return s_RegisteredEvents.TryGetValue(key, out var entry) && entry.Enabled
                    ? AnalyticsResult.Ok
                    : AnalyticsResult.AnalyticsDisabled;
        }

        public static AnalyticsResult Transaction(string productId, decimal amount, string currency) => Transaction(productId, amount, currency, null, null, false);
        public static AnalyticsResult Transaction(string productId, decimal amount, string currency, string receiptPurchaseData, string signature) => Transaction(productId, amount, currency, receiptPurchaseData, signature, false);
        public static AnalyticsResult Transaction(string productId, decimal amount, string currency, string receiptPurchaseData, string signature, bool usingIAPService)
        {
            if (string.IsNullOrEmpty(productId)) throw new ArgumentException("Cannot set productId to an empty or null string");
            if (string.IsNullOrEmpty(currency)) throw new ArgumentException("Cannot set currency to an empty or null string");
            return Result("Transaction");
        }
    }
}
