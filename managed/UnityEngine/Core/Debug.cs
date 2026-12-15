using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Unbound.Runtime;

namespace UnityEngine
{



    public partial interface ILogHandler
    {
        void LogFormat(LogType logType, Object context, string format, params object[] args);
        void LogException(Exception exception, Object context);
    }

    public partial interface ILogger : ILogHandler
    {
        ILogHandler logHandler { get; set; }
        bool logEnabled { get; set; }
        LogType filterLogType { get; set; }
        bool IsLogTypeAllowed(LogType logType);
        void Log(LogType logType, object message);
        void Log(LogType logType, object message, Object context);
        void Log(LogType logType, string tag, object message);
        void Log(LogType logType, string tag, object message, Object context);
        void Log(object message);
        void Log(string tag, object message);
        void Log(string tag, object message, Object context);
        void LogWarning(string tag, object message);
        void LogWarning(string tag, object message, Object context);
        void LogError(string tag, object message);
        void LogError(string tag, object message, Object context);
        void LogFormat(LogType logType, string format, params object[] args);
        void LogException(Exception exception);
    }

    public partial class Logger : ILogger
    {
        const string kNoTagFormat = "{0}";
        const string kTagFormat = "{0}: {1}";

        public Logger(ILogHandler logHandler)
        {
            this.logHandler = logHandler;
            logEnabled = true;
            filterLogType = LogType.Log;
        }

        public ILogHandler logHandler { get; set; }
        public bool logEnabled { get; set; }
        public LogType filterLogType { get; set; }

        public bool IsLogTypeAllowed(LogType logType)
        {
            if (!logEnabled) return false;
            if (logType == LogType.Exception) return true;
            if (filterLogType != LogType.Exception) return logType <= filterLogType;
            return false;
        }

        static string GetString(object message)
        {
            if (message == null) return "Null";
            return message switch
            {
                float f => Unbound.MonoNumberFormat.Format(f, null, CultureInfo.InvariantCulture),
                double d => Unbound.MonoNumberFormat.Format(d, null, CultureInfo.InvariantCulture),
                Enum e => Unbound.MonoEnumNames.ToString(e, null),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                // Any other value as its ToString() reads under Mono (exceptions, tuples of floats).
                _ => Unbound.MonoNumberFormat.ObjectToString(message),
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Log(LogType logType, object message)
        {
            if (IsLogTypeAllowed(logType)) logHandler.LogFormat(logType, null, kNoTagFormat, GetString(message));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Log(LogType logType, object message, Object context)
        {
            if (IsLogTypeAllowed(logType)) logHandler.LogFormat(logType, context, kNoTagFormat, GetString(message));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Log(LogType logType, string tag, object message)
        {
            if (IsLogTypeAllowed(logType)) logHandler.LogFormat(logType, null, kTagFormat, tag, GetString(message));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Log(LogType logType, string tag, object message, Object context)
        {
            if (IsLogTypeAllowed(logType)) logHandler.LogFormat(logType, context, kTagFormat, tag, GetString(message));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Log(object message) => Log(LogType.Log, message);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Log(string tag, object message) => Log(LogType.Log, tag, message);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Log(string tag, object message, Object context) => Log(LogType.Log, tag, message, context);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void LogWarning(string tag, object message) => Log(LogType.Warning, tag, message);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void LogWarning(string tag, object message, Object context) => Log(LogType.Warning, tag, message, context);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void LogError(string tag, object message) => Log(LogType.Error, tag, message);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void LogError(string tag, object message, Object context) => Log(LogType.Error, tag, message, context);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void LogFormat(LogType logType, string format, params object[] args)
        {
            if (IsLogTypeAllowed(logType)) logHandler.LogFormat(logType, null, format, args);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void LogFormat(LogType logType, Object context, string format, params object[] args)
        {
            if (IsLogTypeAllowed(logType)) logHandler.LogFormat(logType, context, format, args);
        }

        public void LogException(Exception exception)
        {
            if (logEnabled) logHandler.LogException(exception, null);
        }

        public void LogException(Exception exception, Object context)
        {
            if (logEnabled) logHandler.LogException(exception, context);
        }
    }

    /// <summary>The default log handler: the native console and Application.logMessageReceived.</summary>
    internal sealed partial class DebugLogHandler : ILogHandler
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
            LogFormat(logType, LogOption.None, 4, context, format, args);

        /// <summary><paramref name="skipFrames"/>: the frames between the stack trace and the
        /// game's call (this method's included).</summary>
        internal void LogFormat(LogType logType, LogOption options, int skipFrames, Object context, string format, params object[] args)
        {
            string message = args == null || args.Length == 0 ? format : Unbound.MonoNumberFormat.Format(CultureInfo.InvariantCulture, format, args);
            bool standardLog = logType is LogType.Log or LogType.Warning or LogType.Error;
            bool measured = Compat.CapturedStackTracesMeasured && standardLog;
            var policy = measured || logType == LogType.Log
                ? Application.GetStackTraceLogType(logType) : StackTraceLogType.Full;
            var trace = (options & LogOption.NoStacktrace) != 0 || policy == StackTraceLogType.None
                ? ""
                : standardLog
                    ? measured && policy == StackTraceLogType.ScriptOnly
                        ? UnityStackTrace.FormatScriptLog(new StackTrace(0, true))
                        : UnityStackTrace.FormatManagedLogFallback(new StackTrace(0, true))
                    : new StackTrace(skipFrames, true).ToString();
            Log.Write(logType, message, trace, context);
        }

        /// <summary>As Unity logs exceptions: the innermost first, then each wrapper as "Rethrow as".</summary>
        public void LogException(Exception exception, Object context)
        {
            if (exception == null) return;
            var formatted = UnityStackTrace.ExceptionText(exception);
            Log.Write(LogType.Exception, formatted.Message, formatted.Trace, context, exception);
        }
    }

    public partial class Debug
    {
        internal static readonly ILogger s_DefaultLogger = new Logger(new DebugLogHandler());
        internal static ILogger s_Logger = s_DefaultLogger;

        public static ILogger unityLogger => s_Logger;

        public static bool developerConsoleEnabled { get; set; }
        public static bool developerConsoleVisible { get; set; }
        internal static bool? s_IsDebugBuildOverride;
        [Unbound.EditorFaithful("always true in the Editor; false in release standalone players")]
        public static bool isDebugBuild
        {
            get
            {
                MainThreadCheck.Check("get_isDebugBuild");
                return s_IsDebugBuildOverride ?? !ProjectInfo.IsStandalonePlayer;
            }
        }
        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Debug.logger is obsolete. Please use Debug.unityLogger instead (UnityUpgradable) -> unityLogger")] public static ILogger logger => s_Logger;

        [Conditional("UNITY_ASSERTIONS")]
        public static void Assert(bool condition)
        {
            if (!condition) unityLogger.Log(LogType.Assert, "Assertion failed");
        }

        [Conditional("UNITY_ASSERTIONS")]
        public static void Assert(bool condition, Object context)
        {
            if (!condition) unityLogger.Log(LogType.Assert, (object)"Assertion failed", context);
        }

        [Conditional("UNITY_ASSERTIONS")]
        public static void Assert(bool condition, object message)
        {
            if (!condition) unityLogger.Log(LogType.Assert, message);
        }

        [Conditional("UNITY_ASSERTIONS")]
        public static void Assert(bool condition, string message)
        {
            if (!condition) unityLogger.Log(LogType.Assert, message);
        }

        [Conditional("UNITY_ASSERTIONS")]
        public static void Assert(bool condition, object message, Object context)
        {
            if (!condition) unityLogger.Log(LogType.Assert, message, context);
        }

        [Conditional("UNITY_ASSERTIONS")]
        public static void Assert(bool condition, string message, Object context)
        {
            if (!condition) unityLogger.Log(LogType.Assert, (object)message, context);
        }

        [Conditional("UNITY_ASSERTIONS")]
        public static void AssertFormat(bool condition, string format, params object[] args)
        {
            if (!condition) unityLogger.LogFormat(LogType.Assert, format, args);
        }

        [Conditional("UNITY_ASSERTIONS")]
        public static void AssertFormat(bool condition, Object context, string format, params object[] args)
        {
            if (!condition) unityLogger.LogFormat(LogType.Assert, context, format, args);
        }

        [Conditional("UNITY_ASSERTIONS")]
        public static void LogAssertion(object message) => unityLogger.Log(LogType.Assert, message);

        [Conditional("UNITY_ASSERTIONS")]
        public static void LogAssertion(object message, Object context) => unityLogger.Log(LogType.Assert, message, context);

        [Conditional("UNITY_ASSERTIONS")]
        public static void LogAssertionFormat(string format, params object[] args) => unityLogger.LogFormat(LogType.Assert, format, args);

        [Conditional("UNITY_ASSERTIONS")]
        public static void LogAssertionFormat(Object context, string format, params object[] args) => unityLogger.LogFormat(LogType.Assert, context, format, args);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Log(object message) => unityLogger.Log(LogType.Log, message);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Log(object message, Object context) => unityLogger.Log(LogType.Log, message, context);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogFormat(string format, params object[] args) => unityLogger.LogFormat(LogType.Log, format, args);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogFormat(Object context, string format, params object[] args) => unityLogger.LogFormat(LogType.Log, context, format, args);

        /// <summary>Through the default handler, the options apply: NoStacktrace gives log
        /// callbacks no stack trace, whatever the type (measured, tests/projects/droppedparams
        /// log.*). Another handler gets the message without them, as in Unity.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogFormat(LogType logType, LogOption logOptions, Object context, string format, params object[] args)
        {
            if (unityLogger.logHandler is DebugLogHandler handler)
            {
                if (unityLogger.IsLogTypeAllowed(logType)) handler.LogFormat(logType, logOptions, 2, context, format, args);
            }
            else
            {
                unityLogger.LogFormat(logType, context, format, args);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogWarning(object message) => unityLogger.Log(LogType.Warning, message);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogWarning(object message, Object context) => unityLogger.Log(LogType.Warning, message, context);

        /// <summary>Compiler/source-location warning logged without a managed stack trace
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabdebug dbg.warn4.*).</summary>
        internal static void LogWarning(string message, string fileName, int lineNumber, int columnNumber) =>
            LogWithoutStacktrace(LogType.Warning, message);

        /// <summary>Player build error logged without a managed stack trace
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabdebug dbg.buildErr.*).</summary>
        [ThreadAndSerializationSafe]
        internal static void LogPlayerBuildError(string message, string file, int line, int column) =>
            LogWithoutStacktrace(LogType.Error, message);

        static void LogWithoutStacktrace(LogType logType, string message) =>
            Unbound.Runtime.Log.Write(logType, message ?? "", "", null);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogWarningFormat(string format, params object[] args) => unityLogger.LogFormat(LogType.Warning, format, args);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogWarningFormat(Object context, string format, params object[] args) => unityLogger.LogFormat(LogType.Warning, context, format, args);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogError(object message) => unityLogger.Log(LogType.Error, message);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogError(object message, Object context) => unityLogger.Log(LogType.Error, message, context);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogErrorFormat(string format, params object[] args) => unityLogger.LogFormat(LogType.Error, format, args);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogErrorFormat(Object context, string format, params object[] args) => unityLogger.LogFormat(LogType.Error, context, format, args);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void LogException(Exception exception) => unityLogger.LogException(exception, null);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void LogException(Exception exception, Object context) => unityLogger.LogException(exception, context);

        /// <summary>Pauses Play mode, as the Editor's pause button: at once (pauseStateChanged
        /// fires inside the call), the frame runs to its end, then no frame runs until unpaused
        /// (measured: tests/projects/messages).</summary>
        public static void Break()
        {
            if (Unbound.Runtime.EditorSession.IsPlaying) Unbound.Runtime.EditorHooks.Current.IsPaused = true;
        }

        [Unbound.EditorFaithful("breaks only into an attached native debugger")]
        public static void DebugBreak() { }

        [Unbound.EditorFaithful("the developer console exists in development players only")]
        public static void ClearDeveloperConsole() { }

        [Unbound.EditorFaithful("drawn in the Scene view only, and in a Game view whose Gizmos are on (off by default)")]
        public static void DrawLine(Vector3 start, Vector3 end, [Internal.DefaultValue("Color.white")] Color color, [Internal.DefaultValue("0.0f")] float duration, [Internal.DefaultValue("true")] bool depthTest) { }
        [Unbound.EditorFaithful("drawn in the Scene view only, and in a Game view whose Gizmos are on (off by default)")]
        public static void DrawLine(Vector3 start, Vector3 end, Color color, float duration) { }
        [Unbound.EditorFaithful("drawn in the Scene view only, and in a Game view whose Gizmos are on (off by default)")]
        public static void DrawLine(Vector3 start, Vector3 end, Color color) { }
        [Unbound.EditorFaithful("drawn in the Scene view only, and in a Game view whose Gizmos are on (off by default)")]
        public static void DrawLine(Vector3 start, Vector3 end) { }
        [Unbound.EditorFaithful("drawn in the Scene view only, and in a Game view whose Gizmos are on (off by default)")]
        public static void DrawRay(Vector3 start, Vector3 dir, [Internal.DefaultValue("Color.white")] Color color, [Internal.DefaultValue("0.0f")] float duration, [Internal.DefaultValue("true")] bool depthTest) { }
        [Unbound.EditorFaithful("drawn in the Scene view only, and in a Game view whose Gizmos are on (off by default)")]
        public static void DrawRay(Vector3 start, Vector3 dir, Color color, float duration) { }
        [Unbound.EditorFaithful("drawn in the Scene view only, and in a Game view whose Gizmos are on (off by default)")]
        public static void DrawRay(Vector3 start, Vector3 dir, Color color) { }
        [Unbound.EditorFaithful("drawn in the Scene view only, and in a Game view whose Gizmos are on (off by default)")]
        public static void DrawRay(Vector3 start, Vector3 dir) { }

        /// <summary>The caller's stack in the Editor's format (this method's own frame first), as UTF-8
        /// without a terminator: at most <c>bufferMax - 1</c> bytes, their count returned. Paths
        /// starting with <paramref name="projectFolder"/> lose it. A buffer of no bytes answers -1
        /// (measured: tests/projects/appfacts; there the Editor also writes past it, which is not
        /// reproduced).</summary>
        public static unsafe int ExtractStackTraceNoAlloc(byte* buffer, int bufferMax, string projectFolder)
        {
            if (bufferMax <= 0) return -1;
            var text = Unbound.Runtime.UnityStackTrace.Format(0, "UnityEngine.Debug:ExtractStackTraceNoAlloc (byte*,int,string)", projectFolder);
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            int count = Math.Min(bytes.Length, bufferMax - 1);
            for (int i = 0; i < count; i++) buffer[i] = bytes[i];
            return count;
        }

        [Unbound.EditorFaithful("the Editor keeps no startup logs (they exist in players): measured empty in tests/projects/appfacts")]
        public static StartupLog[] RetrieveStartupLogs() => Array.Empty<StartupLog>();

        public partial struct StartupLog
        {
            public long timestamp;
            public LogType logType;
            public string message;
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>Where log messages go: Application's log events, then the native console.</summary>
    internal static class Log
    {
        /// <summary>A diagnostic of Unity's engine side: it reaches the Application callbacks and
        /// the console without passing through <c>Debug.unityLogger</c> (the route componentlogs
        /// measured for component rejections, Unity 6000.0.71f1). Plain logs and diagnostics
        /// with measured trace controls honor the configured stack trace setting.</summary>
        internal static void Engine(UnityEngine.LogType type, string message, UnityEngine.Object context,
            bool respectStackTraceSetting = false)
        {
            bool omitTrace = (type == UnityEngine.LogType.Log || respectStackTraceSetting)
                && UnityEngine.Application.GetStackTraceLogType(type) == UnityEngine.StackTraceLogType.None;
            string trace = omitTrace ? "" : new System.Diagnostics.StackTrace(1, true).ToString();
            Write(type, message, trace, context);
        }

        /// <summary>Unbound's own diagnostics (its gaps, data it cannot read) start so.</summary>
        internal const string DiagnosticPrefix = "Unbound: ";

        internal static void Write(UnityEngine.LogType type, string message, string stackTrace, UnityEngine.Object context, Exception exception = null)
        {
            string text = exception != null ? $"{message}\n{stackTrace}" : message;
            if (type == UnityEngine.LogType.Error || type == UnityEngine.LogType.Assert)
                text = $"{message}\n{stackTrace}";
            // An import the Editor made before Play mode (see EarlierImport): its messages are in
            // its log only.
            if (s_EarlierImport > 0)
            {
                Native.Log((int)type, text);
                ConsoleLog.Append(text);
                return;
            }
            // The Editor has no such messages: the game's log handlers (in-game consoles, crash
            // reporting) and Editor Console entries do not see them, only Unbound's console does.
            if (exception != null || message == null || !message.StartsWith(DiagnosticPrefix, StringComparison.Ordinal))
            {
                Unbound.Runtime.EditorHooks.Current.RecordLogEntry(type, message, stackTrace, context);
                UnityEngine.Application.Internal_InvokeLogCallbacks(message, stackTrace, type);
            }
            Native.Log((int)type, text);
            ConsoleLog.Append(text);
        }

        [ThreadStatic] static int s_EarlierImport;

        /// <summary>While an asset is imported that the Editor imports before Play mode (one of the
        /// project's when it opens, not imported again since): the import's messages (an
        /// importer's warnings, its postprocessors' logs) go to Unbound's log only, as the Editor
        /// writes them to its log then, before any Play mode handler or console entry exists
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/importlogs load.*). A custom
        /// Debug.unityLogger.logHandler still receives them (unmeasured).</summary>
        internal static IDisposable EarlierImport(bool earlier)
        {
            if (!earlier) return null;
            s_EarlierImport++;
            return s_EndEarlierImport;
        }

        static readonly IDisposable s_EndEarlierImport = new EndEarlierImport();

        /// <summary>A Play mode step an earlier import makes (a sprite's atlas binding as its
        /// texture loads): its messages are Play mode's, as Unity binds the sprite in Play mode
        /// (tests/projects/spriteatlasmultibind loadLogs). Null outside an earlier import.</summary>
        internal static IDisposable PlayModeStep() => s_EarlierImport > 0 ? new PlayModeStepScope() : null;

        /// <summary>Lifts the earlier imports around a Play mode step and puts them back after it.</summary>
        sealed class PlayModeStepScope : IDisposable
        {
            readonly int m_Saved = s_EarlierImport;
            bool m_Disposed;

            internal PlayModeStepScope() => s_EarlierImport = 0;

            public void Dispose()
            {
                if (m_Disposed) return;
                m_Disposed = true;
                s_EarlierImport = m_Saved;
            }
        }

        /// <summary>Ends one EarlierImport scope (each `using` disposes it once).</summary>
        sealed class EndEarlierImport : IDisposable
        {
            public void Dispose() => s_EarlierImport--;
        }
    }
}
