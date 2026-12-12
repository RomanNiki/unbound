using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Unbound.Runtime;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace UnityEditor
{
    internal partial struct LogEntryStruct
    {
        public UnityEngine.UTF8StringView messagePrefix;
        public UnityEngine.UTF8StringView message;
        public UnityEngine.UTF8StringView callstack;
        public UnityEngine.UTF8StringView timestamp;
        public UnityEngine.UTF8StringView file;
        public int line;
        public int column;
        public LogMessageFlags mode;
        public int instanceID;
        public int identifier;
    }

    [global::System.@FlagsAttribute] internal enum LogMessageFlags
    {
        kNoLogMessageFlags = 0,
        kError = 1,
        kAssert = 2,
        kLog = 4,
        kFatal = 16,
        kAssetImportError = 64,
        kAssetImportWarning = 128,
        kScriptingError = 256,
        kScriptingWarning = 512,
        kScriptingLog = 1024,
        kScriptCompileError = 2048,
        kScriptCompileWarning = 4096,
        kStickyLog = 8192,
        kMayIgnoreLineNumber = 16384,
        kReportBug = 32768,
        kDisplayPreviousErrorInStatusBar = 65536,
        kScriptingException = 131072,
        kDontExtractStacktrace = 262144,
        kScriptingAssertion = 2097152,
        kStacktraceIsPostprocessed = 4194304,
        kIsCalledFromManaged = 8388608,
        FromEditor = 8667136,
        DebugLog = 8668160,
        DebugWarning = 8667648,
        DebugError = 8667392,
        DebugException = 8798208,
        DebugAssert = 10764288,
    }

    internal static partial class LogMessageFlagsExtensions
    {
        public static bool IsInfo(this LogMessageFlags flags) =>
            (flags & (LogMessageFlags.kLog | LogMessageFlags.kScriptingLog)) != 0;

        public static bool IsWarning(this LogMessageFlags flags) =>
            (flags & (LogMessageFlags.kAssetImportWarning | LogMessageFlags.kScriptingWarning | LogMessageFlags.kScriptCompileWarning)) != 0;

        public static bool IsError(this LogMessageFlags flags) =>
            (flags & (LogMessageFlags.kError | LogMessageFlags.kAssert | LogMessageFlags.kFatal | LogMessageFlags.kAssetImportError
                | LogMessageFlags.kScriptingError | LogMessageFlags.kScriptCompileError | LogMessageFlags.kScriptingException
                | LogMessageFlags.kScriptingAssertion)) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal partial class LogEntry
    {
        public string message;
        public string file;
        public int line;
        public int column;
        public int mode;
        public int instanceID;
        public int identifier;
        public int globalLineIndex;
        public int callstackTextStartUTF8;
        public int callstackTextStartUTF16;

        public LogEntry() { }

        internal static void RemoveLogEntriesByMode(int mode) => LogEntries.RemoveByMode(mode);
    }

    internal sealed partial class LogEntries
    {
        const int FlagCollapse = 1;
        const int FlagClearOnPlay = 2;
        const int FlagAutoscroll = 64;
        const int FlagLogLevelLog = 128;
        const int FlagLogLevelWarning = 256;
        const int FlagLogLevelError = 512;
        const int DefaultConsoleFlags = FlagClearOnPlay | FlagAutoscroll | FlagLogLevelLog | FlagLogLevelWarning | FlagLogLevelError;

        const int MaxEntries = 8192;
        const int TrimBatch = 1024;

        struct StoredEntry
        {
            public string Message;
            public string File;
            public int Line;
            public int Column;
            public int Mode;
            public int InstanceID;
            public int Identifier;
            public int GlobalLineIndex;
            public int CallstackTextStartUTF8;
            public int CallstackTextStartUTF16;
        }

        struct VisibleRow
        {
            public int EntryIndex;
            public int Count;
        }

        readonly struct CollapseKey : IEquatable<CollapseKey>
        {
            public readonly string Message;
            public readonly string File;
            public readonly int Line;
            public readonly int Mode;

            public CollapseKey(string message, string file, int line, int mode)
            {
                Message = message;
                File = file;
                Line = line;
                Mode = mode;
            }

            public bool Equals(CollapseKey other) =>
                Line == other.Line
                && Mode == other.Mode
                && string.Equals(Message, other.Message, StringComparison.Ordinal)
                && string.Equals(File, other.File, StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is CollapseKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(Message, File, Line, Mode);
        }

        static readonly object s_Lock = new object();
        static List<StoredEntry> s_Entries = new List<StoredEntry>();
        static List<VisibleRow> s_Visible = new List<VisibleRow>();
        static readonly Dictionary<CollapseKey, int> s_CollapseLookup = new Dictionary<CollapseKey, int>();
        static List<StoredEntry> s_SnapshotEntries;
        static List<VisibleRow> s_SnapshotVisible;
        static int s_SnapshotStatusRowIndex = -1;
        static int s_GettingDepth;
        static int s_ConsoleFlags = DefaultConsoleFlags;
        static string s_FilteringText = "";
        static int s_NextGlobalLineIndex;
        static bool s_ViewDirty = true;
        static int s_ErrorCount;
        static int s_WarningCount;
        static int s_LogCount;
        static int s_StatusRowIndex = -1;

        public static int consoleFlags
        {
            get { lock (s_Lock) return s_ConsoleFlags; }
            set
            {
                lock (s_Lock)
                {
                    if (s_ConsoleFlags == value) return;
                    s_ConsoleFlags = value;
                    s_ViewDirty = true;
                }
            }
        }

        public static void SetConsoleFlag(int bit, bool value)
        {
            lock (s_Lock)
            {
                int updated = value ? (s_ConsoleFlags | bit) : (s_ConsoleFlags & ~bit);
                if (updated == s_ConsoleFlags) return;
                s_ConsoleFlags = updated;
                s_ViewDirty = true;
            }
        }

        public static void SetFilteringText(string filteringText)
        {
            var normalized = filteringText ?? "";
            lock (s_Lock)
            {
                if (string.Equals(s_FilteringText, normalized, StringComparison.Ordinal)) return;
                s_FilteringText = normalized;
                s_ViewDirty = true;
            }
        }

        public static string GetFilteringText()
        {
            lock (s_Lock) return s_FilteringText;
        }

        public static int StartGettingEntries()
        {
            lock (s_Lock)
            {
                EnsureViewLocked();
                if (s_GettingDepth == 0)
                {
                    s_SnapshotEntries = s_Entries;
                    s_SnapshotVisible = s_Visible;
                    s_SnapshotStatusRowIndex = s_StatusRowIndex;
                }
                s_GettingDepth++;
                return s_SnapshotVisible.Count;
            }
        }

        public static void EndGettingEntries()
        {
            lock (s_Lock)
            {
                if (s_GettingDepth <= 0) return;
                s_GettingDepth--;
                if (s_GettingDepth == 0)
                {
                    s_SnapshotEntries = null;
                    s_SnapshotVisible = null;
                    s_SnapshotStatusRowIndex = -1;
                }
            }
        }

        public static int GetCount()
        {
            lock (s_Lock)
            {
                if (s_GettingDepth > 0 && s_SnapshotVisible != null) return s_SnapshotVisible.Count;
                EnsureViewLocked();
                return s_Visible.Count;
            }
        }

        public static void GetCountsByType(ref int errorCount, ref int warningCount, ref int logCount)
        {
            lock (s_Lock)
            {
                EnsureViewLocked();
                errorCount = s_ErrorCount;
                warningCount = s_WarningCount;
                logCount = s_LogCount;
            }
        }

        public static bool GetEntryInternal(int row, [Out] LogEntry outputEntry)
        {
            if (outputEntry == null) return false;
            lock (s_Lock)
            {
                List<StoredEntry> entries;
                List<VisibleRow> visible;
                if (s_GettingDepth > 0 && s_SnapshotVisible != null && s_SnapshotEntries != null)
                {
                    entries = s_SnapshotEntries;
                    visible = s_SnapshotVisible;
                }
                else
                {
                    EnsureViewLocked();
                    entries = s_Entries;
                    visible = s_Visible;
                }
                if ((uint)row >= (uint)visible.Count) return false;
                var entry = entries[visible[row].EntryIndex];
                outputEntry.message = entry.Message;
                outputEntry.file = entry.File;
                outputEntry.line = entry.Line;
                outputEntry.column = entry.Column;
                outputEntry.mode = entry.Mode;
                outputEntry.instanceID = entry.InstanceID;
                outputEntry.identifier = entry.Identifier;
                outputEntry.globalLineIndex = entry.GlobalLineIndex;
                outputEntry.callstackTextStartUTF8 = entry.CallstackTextStartUTF8;
                outputEntry.callstackTextStartUTF16 = entry.CallstackTextStartUTF16;
                return true;
            }
        }

        public static int GetEntryCount(int row)
        {
            lock (s_Lock)
            {
                var visible = s_GettingDepth > 0 && s_SnapshotVisible != null ? s_SnapshotVisible : GetLiveVisibleLocked();
                return (uint)row < (uint)visible.Count ? visible[row].Count : 0;
            }
        }

        public static void GetLinesAndModeFromEntryInternal(int row, int numberOfLines, ref int mask, [In, Out] ref string outString)
        {
            lock (s_Lock)
            {
                List<StoredEntry> entries;
                List<VisibleRow> visible;
                if (s_GettingDepth > 0 && s_SnapshotVisible != null && s_SnapshotEntries != null)
                {
                    entries = s_SnapshotEntries;
                    visible = s_SnapshotVisible;
                }
                else
                {
                    EnsureViewLocked();
                    entries = s_Entries;
                    visible = s_Visible;
                }
                if ((uint)row >= (uint)visible.Count)
                {
                    mask = 0;
                    outString = "";
                    return;
                }
                var entry = entries[visible[row].EntryIndex];
                mask = entry.Mode;
                outString = FirstLines(entry.Message, numberOfLines);
            }
        }

        static List<VisibleRow> GetLiveVisibleLocked()
        {
            EnsureViewLocked();
            return s_Visible;
        }

        public static void Clear()
        {
            lock (s_Lock)
            {
                bool anyToRemove = false;
                for (int i = 0; i < s_Entries.Count; i++)
                {
                    if ((s_Entries[i].Mode & (int)LogMessageFlags.kStickyLog) == 0)
                    {
                        anyToRemove = true;
                        break;
                    }
                }
                if (!anyToRemove) return;
                DetachEntriesForMutationLocked();
                int write = 0;
                for (int i = 0; i < s_Entries.Count; i++)
                {
                    if ((s_Entries[i].Mode & (int)LogMessageFlags.kStickyLog) != 0)
                        s_Entries[write++] = s_Entries[i];
                }
                if (write < s_Entries.Count)
                {
                    s_Entries.RemoveRange(write, s_Entries.Count - write);
                    s_ViewDirty = true;
                }
            }
        }

        public static string GetStatusText()
        {
            lock (s_Lock)
            {
                if (s_Entries.Count == 0) return "";
                return FirstLines(s_Entries[s_Entries.Count - 1].Message, 1);
            }
        }

        public static int GetStatusMask()
        {
            lock (s_Lock) return s_Entries.Count == 0 ? 0 : s_Entries[s_Entries.Count - 1].Mode;
        }

        public static int GetStatusViewErrorIndex()
        {
            lock (s_Lock)
            {
                if (s_GettingDepth > 0 && s_SnapshotVisible != null)
                    return s_SnapshotStatusRowIndex;
                EnsureViewLocked();
                return s_StatusRowIndex;
            }
        }

        public static void ClickStatusBar(int count) =>
            Stubs.Ignored("UnityEditor.LogEntries.ClickStatusBar", "Unbound has no Editor Console UI");

        public static void RowGotDoubleClicked(int index) =>
            Stubs.Ignored("UnityEditor.LogEntries.RowGotDoubleClicked", "Unbound has no Editor Console UI");

        public static void OpenFileOnSpecificLineAndColumn(string filePath, int line, int column) =>
            Stubs.Ignored("UnityEditor.LogEntries.OpenFileOnSpecificLineAndColumn", "Unbound has no external script editor UI");

        public static void AddMessageWithDoubleClickCallback(LogEntry outputEntry)
        {
            if (outputEntry == null) return;
            var msg = outputEntry.message ?? "";
            int utf16Start = outputEntry.callstackTextStartUTF16 > 0 ? outputEntry.callstackTextStartUTF16 : msg.Length;
            int utf8Start = outputEntry.callstackTextStartUTF8 > 0 ? outputEntry.callstackTextStartUTF8 : Encoding.UTF8.GetByteCount(msg);
            RecordEntry(msg, outputEntry.file ?? "", outputEntry.line, outputEntry.column, outputEntry.mode,
                outputEntry.instanceID, outputEntry.identifier, utf8Start, utf16Start);
            var flags = (LogMessageFlags)outputEntry.mode;
            var type = flags.IsError() ? UnityEngine.LogType.Error : flags.IsWarning() ? UnityEngine.LogType.Warning : UnityEngine.LogType.Log;
            Unbound.Runtime.Native.Log((int)type, msg);
        }

        internal static int GetEntryRowIndex(int globalIndex, int indexHint = -1)
        {
            lock (s_Lock)
            {
                List<StoredEntry> entries;
                List<VisibleRow> visible;
                if (s_GettingDepth > 0 && s_SnapshotVisible != null && s_SnapshotEntries != null)
                {
                    entries = s_SnapshotEntries;
                    visible = s_SnapshotVisible;
                }
                else
                {
                    EnsureViewLocked();
                    entries = s_Entries;
                    visible = s_Visible;
                }
                if ((uint)indexHint < (uint)visible.Count
                    && entries[visible[indexHint].EntryIndex].GlobalLineIndex == globalIndex)
                    return indexHint;
                for (int i = 0; i < visible.Count; i++)
                {
                    if (entries[visible[i].EntryIndex].GlobalLineIndex == globalIndex)
                        return i;
                }
                return -1;
            }
        }

        internal static string GetCallstackFormattedSignatureInternal(MethodBase methodInfo)
        {
            if (methodInfo == null) return "";
            var sb = new StringBuilder();
            if (methodInfo.DeclaringType != null)
                sb.Append(methodInfo.DeclaringType.FullName).Append(':');
            sb.Append(methodInfo.Name).Append(" (");
            var parameters = methodInfo.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(parameters[i].ParameterType.FullName ?? parameters[i].ParameterType.Name);
            }
            sb.Append(')');
            return sb.ToString();
        }

        /// <summary>
        /// Entries straight into the console (com.unity.logging's console sink): as in the Editor they
        /// skip Application's log callbacks and the log file; Unbound's console is its output.
        /// </summary>
        public static unsafe void AddMessagesImpl(void* messagesBuffer, int messagesBufferLength)
        {
            if (messagesBuffer == null || messagesBufferLength <= 0) return;
            var entries = (LogEntryStruct*)messagesBuffer;
            for (int i = 0; i < messagesBufferLength; i++)
            {
                ref var entry = ref entries[i];
                var mode = entry.mode;
                var type = mode.IsError() ? UnityEngine.LogType.Error : mode.IsWarning() ? UnityEngine.LogType.Warning : UnityEngine.LogType.Log;
                var body = Text(entry.messagePrefix) + Text(entry.message);
                var callstack = Text(entry.callstack);
                var text = callstack.Length > 0 ? body + "\n" + callstack : body;
                int utf16Start = callstack.Length > 0 ? body.Length + 1 : body.Length;
                int utf8Start = callstack.Length > 0 ? Encoding.UTF8.GetByteCount(body) + 1 : Encoding.UTF8.GetByteCount(body);
                RecordEntry(text, Text(entry.file), entry.line, entry.column, (int)mode, entry.instanceID, entry.identifier, utf8Start, utf16Start);
                Unbound.Runtime.Native.Log((int)type, text);
            }
        }

        internal static void Record(UnityEngine.LogType type, string message, string stackTrace, UnityEngine.Object context)
        {
            var body = message ?? "";
            string full;
            int utf16Start;
            int utf8Start;
            if (!string.IsNullOrEmpty(stackTrace))
            {
                full = body + "\n" + stackTrace;
                utf16Start = body.Length + 1;
                utf8Start = Encoding.UTF8.GetByteCount(body) + 1;
            }
            else
            {
                full = body;
                utf16Start = body.Length;
                utf8Start = Encoding.UTF8.GetByteCount(body);
            }
            int mode = type switch
            {
                UnityEngine.LogType.Error => (int)LogMessageFlags.DebugError,
                UnityEngine.LogType.Assert => (int)LogMessageFlags.DebugAssert,
                UnityEngine.LogType.Warning => (int)LogMessageFlags.DebugWarning,
                UnityEngine.LogType.Exception => (int)LogMessageFlags.DebugException,
                _ => (int)LogMessageFlags.DebugLog,
            };
            int instanceId = context != null ? context.m_InstanceID : 0;
            RecordEntry(full, "", 0, 0, mode, instanceId, 0, utf8Start, utf16Start);
        }

        internal static void RemoveByMode(int mode)
        {
            lock (s_Lock)
            {
                bool anyToRemove = false;
                for (int i = 0; i < s_Entries.Count; i++)
                {
                    if ((s_Entries[i].Mode & mode) != 0)
                    {
                        anyToRemove = true;
                        break;
                    }
                }
                if (!anyToRemove) return;
                DetachEntriesForMutationLocked();
                int write = 0;
                for (int i = 0; i < s_Entries.Count; i++)
                {
                    if ((s_Entries[i].Mode & mode) == 0)
                        s_Entries[write++] = s_Entries[i];
                }
                if (write < s_Entries.Count)
                {
                    s_Entries.RemoveRange(write, s_Entries.Count - write);
                    s_ViewDirty = true;
                }
            }
        }

        internal static void ResetForTests()
        {
            lock (s_Lock)
            {
                s_Entries = new List<StoredEntry>();
                s_Visible = new List<VisibleRow>();
                s_CollapseLookup.Clear();
                s_SnapshotEntries = null;
                s_SnapshotVisible = null;
                s_SnapshotStatusRowIndex = -1;
                s_GettingDepth = 0;
                s_ConsoleFlags = DefaultConsoleFlags;
                s_FilteringText = "";
                s_NextGlobalLineIndex = 0;
                s_ErrorCount = 0;
                s_WarningCount = 0;
                s_LogCount = 0;
                s_StatusRowIndex = -1;
                s_ViewDirty = false;
            }
        }

        static void DetachEntriesForMutationLocked()
        {
            if (s_GettingDepth > 0 && ReferenceEquals(s_Entries, s_SnapshotEntries))
                s_Entries = new List<StoredEntry>(s_Entries);
        }

        static void RecordEntry(string message, string file, int line, int column, int mode, int instanceId, int identifier, int utf8Start, int utf16Start)
        {
            lock (s_Lock)
            {
                DetachEntriesForMutationLocked();
                if (s_Entries.Count >= MaxEntries)
                    s_Entries.RemoveRange(0, TrimBatch);
                s_Entries.Add(new StoredEntry
                {
                    Message = message ?? "",
                    File = file ?? "",
                    Line = line,
                    Column = column,
                    Mode = mode,
                    InstanceID = instanceId,
                    Identifier = identifier,
                    GlobalLineIndex = s_NextGlobalLineIndex++,
                    CallstackTextStartUTF8 = utf8Start,
                    CallstackTextStartUTF16 = utf16Start,
                });
                s_ViewDirty = true;
            }
        }

        static void EnsureViewLocked()
        {
            if (!s_ViewDirty) return;
            if (s_GettingDepth > 0 && ReferenceEquals(s_Visible, s_SnapshotVisible))
                s_Visible = new List<VisibleRow>(s_Entries.Count);
            else
                s_Visible.Clear();
            s_CollapseLookup.Clear();
            s_ErrorCount = 0;
            s_WarningCount = 0;
            s_LogCount = 0;
            s_StatusRowIndex = -1;

            bool collapse = (s_ConsoleFlags & FlagCollapse) != 0;
            bool showLog = (s_ConsoleFlags & FlagLogLevelLog) != 0;
            bool showWarn = (s_ConsoleFlags & FlagLogLevelWarning) != 0;
            bool showErr = (s_ConsoleFlags & FlagLogLevelError) != 0;
            bool hasFilter = s_FilteringText.Length > 0;
            int lastIndex = s_Entries.Count - 1;

            for (int i = 0; i < s_Entries.Count; i++)
            {
                var entry = s_Entries[i];
                if (hasFilter
                    && entry.Message.IndexOf(s_FilteringText, StringComparison.OrdinalIgnoreCase) < 0
                    && entry.File.IndexOf(s_FilteringText, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                var flags = (LogMessageFlags)entry.Mode;
                bool isErr = flags.IsError();
                bool isWarn = !isErr && flags.IsWarning();
                bool isVisible = isErr ? showErr : isWarn ? showWarn : showLog;

                if (collapse)
                {
                    var key = new CollapseKey(entry.Message, entry.File, entry.Line, entry.Mode);
                    if (s_CollapseLookup.TryGetValue(key, out int existingRow))
                    {
                        if (existingRow >= 0)
                        {
                            var row = s_Visible[existingRow];
                            row.Count++;
                            s_Visible[existingRow] = row;
                            if (i == lastIndex) s_StatusRowIndex = existingRow;
                        }
                        continue;
                    }
                    if (isErr) s_ErrorCount++;
                    else if (isWarn) s_WarningCount++;
                    else s_LogCount++;
                    if (isVisible)
                    {
                        int newRow = s_Visible.Count;
                        s_CollapseLookup[key] = newRow;
                        s_Visible.Add(new VisibleRow { EntryIndex = i, Count = 1 });
                        if (i == lastIndex) s_StatusRowIndex = newRow;
                    }
                    else
                    {
                        s_CollapseLookup[key] = -1;
                    }
                }
                else
                {
                    if (isErr) s_ErrorCount++;
                    else if (isWarn) s_WarningCount++;
                    else s_LogCount++;
                    if (isVisible)
                    {
                        int newRow = s_Visible.Count;
                        s_Visible.Add(new VisibleRow { EntryIndex = i, Count = 1 });
                        if (i == lastIndex) s_StatusRowIndex = newRow;
                    }
                }
            }
            s_ViewDirty = false;
        }

        static string FirstLines(string text, int maxLines)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (maxLines <= 0) maxLines = 1;
            int lines = 1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    if (lines >= maxLines)
                    {
                        int end = i > 0 && text[i - 1] == '\r' ? i - 1 : i;
                        return text.Substring(0, end);
                    }
                    lines++;
                }
            }
            return text.EndsWith('\r') ? text.Substring(0, text.Length - 1) : text;
        }

        static string Text(UnityEngine.UTF8StringView view) => view.utf8Ptr == IntPtr.Zero || view.utf8Length <= 0 ? "" : view.ToString();
    }

    [global::UnityEditor.@EditorWindowTitleAttribute(title = "Console", useTypeNameAsIconName = true)] internal partial class ConsoleWindow : EditorWindow
    {
        public ConsoleWindow()
        {
            if (Compat.DefaultConstructorStateMeasured)
                position = new Rect(200f, 200f, 800f, 400f);
        }

        [Unbound.ImplementedIn("6000.0")]
        internal void OnEnable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ConsoleWindow.OnEnable");
                return;
            }
            wantsLessLayoutEvents = true;
            titleContent = GetLocalizedTitleContent();
        }

        internal static unsafe void AddMessages(NativeArray<LogEntryStruct> messages) =>
            LogEntries.AddMessagesImpl(messages.GetUnsafeReadOnlyPtr(), messages.Length);

        internal static unsafe void AddMessage(ref LogEntryStruct message)
        {
            fixed (LogEntryStruct* entry = &message) LogEntries.AddMessagesImpl(entry, 1);
        }
    }
}
