using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Unbound.Runtime;

namespace UnityEngine.Analytics
{
    public enum AnalyticsSessionState
    {
        kSessionStopped = 0,
        kSessionStarted = 1,
        kSessionPaused = 2,
        kSessionResumed = 3,
    }

    /// <summary>
    /// The analytics session of the Editor with Unity services not logged in: each Play mode starts a
    /// session, counted and identified in the project's preferences (<c>unity.player_session_count</c>,
    /// <c>unity.player_sessionid</c>, and the user id <c>unity.cloud_userid</c>, made once as 32
    /// lowercase hex digits), with no identity token; nothing is sent and no event is raised, not even
    /// to subscribers added before the scene loads. The preferences survive PlayerPrefs.DeleteAll.
    /// Each value is read on the main thread only. Matches the Unity 6000.0.71f1 Editor with services
    /// disabled (tests/projects/analyticssession); with services enabled the session reports it.
    /// </summary>
    public static partial class AnalyticsSessionInfo
    {
        public delegate void SessionStateChanged(AnalyticsSessionState sessionState, long sessionId, long sessionElapsedTime, bool sessionChanged);
        public delegate void IdentityTokenChanged(string token);

        internal const string CountKey = "unity.player_session_count";
        internal const string SessionIdKey = "unity.player_sessionid";
        internal const string UserIdKey = "unity.cloud_userid";

        static AnalyticsSessionState s_State = AnalyticsSessionState.kSessionStopped;
        static long s_SessionId;
        static long s_Count;
        static bool s_FirstRun;
        static string s_UserId = "";
        static string s_CustomUserId = "";
        static string s_CustomDeviceId = "";
        static readonly Stopwatch s_Elapsed = new Stopwatch();

        static event SessionStateChanged s_SessionStateChanged;
        static event IdentityTokenChanged s_IdentityTokenChanged;

        /// <summary>Subscribing is a script's use of the session (no thread check, as Unity's
        /// field-like events have none).</summary>
        public static event SessionStateChanged sessionStateChanged
        {
            add { CheckServicesDisabled(SessionServicesMember); s_SessionStateChanged += value; }
            remove => s_SessionStateChanged -= value;
        }

        public static event IdentityTokenChanged identityTokenChanged
        {
            add { CheckServicesDisabled(SessionServicesMember); s_IdentityTokenChanged += value; }
            remove => s_IdentityTokenChanged -= value;
        }

        internal const string SessionServicesMember = "AnalyticsSessionInfo with Unity services enabled in project settings";
        internal const string RemoteSettingsServicesMember = "RemoteSettings with Unity services enabled in project settings";

        /// <summary>With legacy Analytics enabled in project settings on Unity 6000.0 for an
        /// unbound offline project, <see cref="AnalyticsSessionInfo"/> is measured
        /// (tests/projects/editorserviceslifecycle: same session fields, <see cref="identityToken"/>
        /// matches <see cref="userId"/>, no events). Bound projects, other release families, and
        /// <see cref="RemoteSettings"/> with services enabled still report unsupported on use.</summary>
        internal static void CheckServicesDisabled(string member)
        {
            EditorServiceSettings.Ensure();
            if (!EditorServiceSettings.Configured) return;
            if (member == SessionServicesMember
                && Compat.OfflineLegacyAnalyticsMeasured
                && !EditorHooks.Current.IsCloudProjectBound)
                return;
            Stubs.NotImplemented(member);
        }

        /// <summary>A script reads or writes the session on the main thread.</summary>
        static void Check(string binding)
        {
            MainThreadCheck.Check(binding);
            CheckServicesDisabled(SessionServicesMember);
        }

        /// <summary>Play mode started: a new session, the count and ids written to the preferences.</summary>
        internal static void BeginPlaySession()
        {
            UnityEngine.Identifiers.Identifiers.BeginPlayMode();
            UnityEngine.CrashReportHandler.CrashReportHandler.BeginPlayMode();
            long.TryParse(PlayerPrefs.GetString(CountKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out long previous);
            s_Count = Math.Max(0, previous) + 1;
            s_FirstRun = s_Count == 1;
            PlayerPrefs.SetString(CountKey, s_Count.ToString(CultureInfo.InvariantCulture));
            s_SessionId = System.Random.Shared.NextInt64(1, long.MaxValue);
            PlayerPrefs.SetString(SessionIdKey, s_SessionId.ToString(CultureInfo.InvariantCulture));
            s_UserId = PlayerPrefs.GetString(UserIdKey);
            if (string.IsNullOrEmpty(s_UserId))
            {
                s_UserId = Guid.NewGuid().ToString("N");
                PlayerPrefs.SetString(UserIdKey, s_UserId);
            }
            s_State = AnalyticsSessionState.kSessionStarted;
            s_Elapsed.Restart();
        }

        internal static void CallSessionStateChanged(AnalyticsSessionState sessionState, long sessionId, long sessionElapsedTime, bool sessionChanged) =>
            s_SessionStateChanged?.Invoke(sessionState, sessionId, sessionElapsedTime, sessionChanged);

        internal static void CallIdentityTokenChanged(string token) => s_IdentityTokenChanged?.Invoke(token);

        public static AnalyticsSessionState sessionState { get { Check("get_sessionState"); return s_State; } }
        public static long sessionId { get { Check("get_sessionId"); return s_SessionId; } }
        public static long sessionCount { get { Check("get_sessionCount"); return s_Count; } }
        public static long sessionElapsedTime { get { Check("get_sessionElapsedTime"); return s_Elapsed.ElapsedMilliseconds; } }
        public static bool sessionFirstRun { get { Check("get_sessionFirstRun"); return s_FirstRun; } }
        public static string userId { get { Check("get_userId"); return s_UserId; } }
        public static string identityToken
        {
            get
            {
                Check("get_identityToken");
                return Compat.OfflineLegacyAnalyticsMeasured
                    && EditorServiceSettings.Configured
                    && !EditorHooks.Current.IsCloudProjectBound
                    ? s_UserId
                    : "";
            }
        }

        public static string customUserId
        {
            get { Check("get_customUserIdInternal"); return s_CustomUserId; }
            set { Check("set_customUserIdInternal"); s_CustomUserId = value ?? ""; }
        }

        public static string customDeviceId
        {
            get { Check("get_customDeviceIdInternal"); return s_CustomDeviceId; }
            set { Check("set_customDeviceIdInternal"); s_CustomDeviceId = value ?? ""; }
        }
    }
}

namespace UnityEngine
{
    /// <summary>
    /// Remote settings with Unity services not logged in: no settings arrive, so every getter
    /// returns its default (0, "", false, null for objects and dictionaries, the given default) and
    /// ForceUpdate fetches nothing and raises no event. Each call is for the main thread only. With
    /// services enabled in the project's settings (unmeasured) the calls report it.
    /// Matches the Unity 6000.0.71f1 Editor (tests/projects/analyticssession).
    /// </summary>
    public static partial class RemoteSettings
    {
        public delegate void UpdatedEventHandler();

        static event UpdatedEventHandler s_Updated;
        static event Action s_BeforeFetchFromServer;
        static event Action<bool, bool, int> s_Completed;

        /// <summary>Subscribing is a script's use of RemoteSettings (no thread check, as Unity's
        /// field-like events have none).</summary>
        public static event UpdatedEventHandler Updated
        {
            add { CheckServices(); s_Updated += value; }
            remove => s_Updated -= value;
        }

        public static event Action BeforeFetchFromServer
        {
            add { CheckServices(); s_BeforeFetchFromServer += value; }
            remove => s_BeforeFetchFromServer -= value;
        }

        public static event Action<bool, bool, int> Completed
        {
            add { CheckServices(); s_Completed += value; }
            remove => s_Completed -= value;
        }

        static void CheckServices() =>
            UnityEngine.Analytics.AnalyticsSessionInfo.CheckServicesDisabled(UnityEngine.Analytics.AnalyticsSessionInfo.RemoteSettingsServicesMember);

        static void Check(string binding)
        {
            MainThreadCheck.Check(binding);
            CheckServices();
        }

        internal static void RemoteSettingsUpdated(bool wasLastUpdatedFromServer) => s_Updated?.Invoke();
        internal static void RemoteSettingsBeforeFetchFromServer() => s_BeforeFetchFromServer?.Invoke();
        internal static void RemoteSettingsUpdateCompleted(bool wasLastUpdatedFromServer, bool settingsChanged, int response) =>
            s_Completed?.Invoke(wasLastUpdatedFromServer, settingsChanged, response);

        [Obsolete("Calling CallOnUpdate() is not necessary any more and should be removed. Use RemoteSettingsUpdated instead", true)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static void CallOnUpdate() => throw new NotSupportedException("Calling CallOnUpdate() is not necessary any more and should be removed.");

        public static void ForceUpdate() => Check("ForceUpdate");

        public static bool WasLastUpdatedFromServer() { Check("WasLastUpdatedFromServer"); return false; }

        public static int GetInt(string key) => GetInt(key, 0);
        public static int GetInt(string key, int defaultValue) { Check("GetInt"); return defaultValue; }
        public static long GetLong(string key) => GetLong(key, 0L);
        public static long GetLong(string key, long defaultValue) { Check("GetLong"); return defaultValue; }
        public static float GetFloat(string key) => GetFloat(key, 0f);
        public static float GetFloat(string key, float defaultValue) { Check("GetFloat"); return defaultValue; }
        public static string GetString(string key) => GetString(key, "");
        public static string GetString(string key, string defaultValue) { Check("GetString"); return defaultValue; }
        public static bool GetBool(string key) => GetBool(key, false);
        public static bool GetBool(string key, bool defaultValue) { Check("GetBool"); return defaultValue; }
        public static bool HasKey(string key) { Check("HasKey"); return false; }
        public static int GetCount() { Check("GetCount"); return 0; }
        public static string[] GetKeys() { Check("GetKeys"); return Array.Empty<string>(); }

        public static T GetObject<T>(string key = "") => (T)GetObject(typeof(T), key);

        public static object GetObject(Type type, string key = "")
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            CheckDeserializable(type);
            return GetAsScriptingObject(type, null, key);
        }

        public static object GetObject(string key, object defaultValue)
        {
            if (defaultValue == null) throw new ArgumentNullException(nameof(defaultValue));
            var type = defaultValue.GetType();
            CheckDeserializable(type);
            return GetAsScriptingObject(type, defaultValue, key);
        }

        /// <summary>Settings deserialize into new plain objects only.</summary>
        static void CheckDeserializable(Type type)
        {
            if (type.IsAbstract || type.IsSubclassOf(typeof(Object)))
                throw new ArgumentException("Cannot deserialize to new instances of type '" + type.Name + ".'");
        }

        internal static object GetAsScriptingObject(Type t, object defaultValue, string key)
        {
            Check("GetAsScriptingObject");
            return defaultValue;
        }

        public static IDictionary<string, object> GetDictionary(string key = "")
        {
            UseSafeLock();
            ReleaseSafeLock();
            return null;
        }

        internal static void UseSafeLock() => Check("UseSafeLock");
        internal static void ReleaseSafeLock() { }
        internal static IntPtr GetSafeTopMap() => IntPtr.Zero;
    }
}
