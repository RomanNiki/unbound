using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    internal sealed class GuiStreamEvent
    {
        internal string ControlId;
        internal string Kind;
        internal JsonNode Value;
    }

    internal sealed class GuiStreamCommand
    {
        internal string Id;
        internal string Kind;
        internal string Label = "";
        internal string Text = "";
        internal string Tooltip = "";
        internal JsonNode Value;
        internal double? Min;
        internal double? Max;
        internal string[] Options;
        internal string MessageType;
        internal bool Enabled = true;
        internal bool Bold;
        internal int Indent;
        internal string ObjectType = "";

        internal JsonObject ToJson()
        {
            var obj = new JsonObject
            {
                ["id"] = Id ?? "",
                ["kind"] = Kind ?? "",
                ["label"] = Label ?? "",
                ["text"] = Text ?? "",
                ["tooltip"] = Tooltip ?? "",
                ["value"] = Value?.DeepClone(),
                ["enabled"] = Enabled,
                ["bold"] = Bold,
                ["indent"] = Indent,
                ["objectType"] = ObjectType ?? "",
            };
            if (Min.HasValue) obj["min"] = Min.Value;
            if (Max.HasValue) obj["max"] = Max.Value;
            if (Options != null && Options.Length > 0)
            {
                var arr = new JsonArray();
                for (int i = 0; i < Options.Length; i++)
                    arr.Add(Options[i] ?? "");
                obj["options"] = arr;
            }
            if (!string.IsNullOrEmpty(MessageType))
                obj["messageType"] = MessageType;
            return obj;
        }
    }
}

namespace Unbound.Editor
{
    using Unbound.Runtime;

    /// <summary>
    /// Opt-in IMGUI and UI Toolkit recording stream for rendering custom C# <see cref="Editor"/>,
    /// <see cref="PropertyDrawer"/>, and <see cref="EditorWindow"/> GUIs inside the native Editor UI.
    /// Completely dormant when <see cref="IsRecording"/> is <c>false</c>.
    /// </summary>
    internal static class EditorGuiStream
    {
        sealed class RecordingFrame
        {
            internal readonly List<GuiStreamCommand> Commands = new List<GuiStreamCommand>(32);
            internal readonly Dictionary<string, GuiStreamEvent> Events = new Dictionary<string, GuiStreamEvent>(StringComparer.Ordinal);
            internal int NextControlIndex;
            internal bool GuiChanged;
            internal bool OwnsGuiSession;

            // Saved ambient IMGUI / EditorGUI state restored when the frame ends.
            internal Event PrevEvent;
            internal bool PrevEnabled;
            internal bool PrevChanged;
            internal Color PrevColor;
            internal Color PrevContentColor;
            internal Color PrevBackgroundColor;
            internal int PrevIndentLevel;
            internal bool PrevShowMixedValue;
            internal bool PrevWideMode;
            internal float PrevLabelWidth;
            internal float PrevFieldWidth;
            internal GUILayoutUtility.OuterLayout PrevOuterLayout;
        }

        [ThreadStatic] static Stack<RecordingFrame> s_Frames;
        [ThreadStatic] static RecordingFrame s_Current;
        [ThreadStatic] static int s_SuppressDepth;

        static void SyncRuntimeFlags()
        {
            Unbound.Runtime.EditorGuiStream.IsRecording = s_Current != null && s_SuppressDepth == 0;
            Unbound.Runtime.EditorGuiStream.IsLayoutStreamActive = s_Current != null;
        }

        internal static bool IsRecording => s_Current != null && s_SuppressDepth == 0;

        /// <summary>True whenever any stream frame is active on this thread, even while leaf
        /// command emission is temporarily suppressed (used by layout helpers so GUILayout
        /// never throws during synthetic Repaint recording).</summary>
        internal static bool IsLayoutStreamActive => s_Current != null;

        internal readonly struct SuppressScope : IDisposable
        {
            readonly bool m_Active;

            internal SuppressScope(bool active)
            {
                m_Active = active;
                if (active)
                {
                    s_SuppressDepth++;
                    SyncRuntimeFlags();
                }
            }

            public void Dispose()
            {
                if (m_Active && s_SuppressDepth > 0)
                {
                    s_SuppressDepth--;
                    SyncRuntimeFlags();
                }
            }
        }

        internal static SuppressScope Suppress() => new SuppressScope(s_Current != null);

        internal static List<GuiStreamEvent> ParseEvents(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object) return null;
            if (!args.TryGetProperty("events", out var evArr) || evArr.ValueKind != JsonValueKind.Array)
                return null;

            List<GuiStreamEvent> list = null;
            foreach (var item in evArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string controlId = item.TryGetProperty("controlId", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString()
                    : null;
                if (string.IsNullOrEmpty(controlId)) continue;
                string kind = item.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String
                    ? kindEl.GetString()
                    : "change";
                JsonNode val = item.TryGetProperty("value", out var valEl)
                    ? JsonNode.Parse(valEl.GetRawText())
                    : null;
                list ??= new List<GuiStreamEvent>();
                list.Add(new GuiStreamEvent
                {
                    ControlId = controlId,
                    Kind = kind ?? "change",
                    Value = val,
                });
            }
            return list;
        }

        internal static JsonArray CommandsToJson(IReadOnlyList<GuiStreamCommand> commands)
        {
            var arr = new JsonArray();
            if (commands == null) return arr;
            for (int i = 0; i < commands.Count; i++)
                arr.Add(commands[i].ToJson());
            return arr;
        }

        internal static void Begin(IReadOnlyList<GuiStreamEvent> events = null, int scopeId = 0)
        {
            var frame = new RecordingFrame
            {
                PrevEvent = Event.current,
                PrevEnabled = GUI.enabled,
                PrevChanged = GUI.changed,
                PrevColor = GUI.color,
                PrevContentColor = GUI.contentColor,
                PrevBackgroundColor = GUI.backgroundColor,
                PrevIndentLevel = EditorGUI.indentLevel,
                PrevShowMixedValue = EditorGUI.showMixedValue,
                PrevWideMode = EditorGUIUtility.wideMode,
                PrevLabelWidth = EditorGUIUtility.labelWidth,
                PrevFieldWidth = EditorGUIUtility.fieldWidth,
                PrevOuterLayout = GUILayoutUtility.SaveOuter(),
                OwnsGuiSession = s_Current == null,
            };

            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    var ev = events[i];
                    if (ev != null && !string.IsNullOrEmpty(ev.ControlId))
                        frame.Events[ev.ControlId] = ev;
                }
            }

            s_Frames ??= new Stack<RecordingFrame>();
            if (s_Current != null) s_Frames.Push(s_Current);
            s_Current = frame;
            SyncRuntimeFlags();

            try
            {
                Event.current = new Event { type = EventType.Repaint };
                if (frame.OwnsGuiSession)
                {
                    int effectiveScope = scopeId != 0 ? scopeId : 0x554E4244;
                    GUIUtility.BeginGUI(skinMode: 1, instanceID: effectiveScope, useGUILayout: 1);
                }
                GUI.enabled = true;
                GUI.changed = false;
                EditorGUI.indentLevel = 0;
                EditorGUI.showMixedValue = false;
                EditorGUIUtility.wideMode = true;
                EditorGUIUtility.labelWidth = 0f;
                EditorGUIUtility.fieldWidth = 0f;
            }
            catch
            {
                RestoreAmbientState(frame);
                s_Current = s_Frames != null && s_Frames.Count > 0 ? s_Frames.Pop() : null;
                SyncRuntimeFlags();
                throw;
            }
        }

        static void RestoreAmbientState(RecordingFrame frame)
        {
            GUILayoutUtility.RestoreOuter(frame.PrevOuterLayout);
            Event.current = frame.PrevEvent;
            GUI.enabled = frame.PrevEnabled;
            GUI.changed = frame.PrevChanged;
            GUI.color = frame.PrevColor;
            GUI.contentColor = frame.PrevContentColor;
            GUI.backgroundColor = frame.PrevBackgroundColor;
            EditorGUI.indentLevel = frame.PrevIndentLevel;
            EditorGUI.showMixedValue = frame.PrevShowMixedValue;
            EditorGUIUtility.wideMode = frame.PrevWideMode;
            EditorGUIUtility.labelWidth = frame.PrevLabelWidth;
            EditorGUIUtility.fieldWidth = frame.PrevFieldWidth;
        }

        internal static List<GuiStreamCommand> End(out bool guiChanged, bool hadException = false)
        {
            var frame = s_Current;
            if (frame == null)
            {
                guiChanged = false;
                return new List<GuiStreamCommand>();
            }

            guiChanged = GUI.changed || frame.GuiChanged;
            var commands = frame.Commands;

            try
            {
                if (frame.OwnsGuiSession)
                {
                    if (hadException) GUIUtility.EndGUIAfterException();
                    else GUIUtility.EndGUI(1);
                }
            }
            finally
            {
                RestoreAmbientState(frame);
                s_Current = s_Frames != null && s_Frames.Count > 0 ? s_Frames.Pop() : null;
                SyncRuntimeFlags();
            }

            return commands;
        }

        internal static List<GuiStreamCommand> Record(
            int scopeId,
            IReadOnlyList<GuiStreamEvent> events,
            Action drawAction,
            out bool guiChanged)
        {
            Begin(events, scopeId);
            bool failed = false;
            bool exitedGui = false;
            try
            {
                drawAction?.Invoke();
            }
            catch (Exception ex) when (GUIUtility.IsExitGUIException(ex))
            {
                // Normal IMGUI control-flow early exit (e.g. GUIUtility.ExitGUI()) may skip EndHorizontal/EndVertical.
                exitedGui = true;
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                if (failed) End(out _, hadException: true);
            }
            return End(out guiChanged, hadException: exitedGui);
        }

        // ── Deterministic ID + Event Lookup ──────────────────────────────────────────────────

        static string NextId()
        {
            var f = s_Current;
            return $"ctrl_{f.NextControlIndex++}";
        }

        static bool TryConsumeEvent(string id, out GuiStreamEvent ev)
        {
            var f = s_Current;
            if (f != null && f.Events.TryGetValue(id, out ev))
            {
                f.Events.Remove(id);
                return true;
            }
            ev = null;
            return false;
        }

        static void Emit(GuiStreamCommand cmd)
        {
            s_Current?.Commands.Add(cmd);
        }

        static void MarkChanged()
        {
            GUI.changed = true;
            if (s_Current != null) s_Current.GuiChanged = true;
        }

        static string LabelText(GUIContent content) => content?.text ?? "";
        static string LabelTooltip(GUIContent content) => content?.tooltip ?? "";

        static bool IsBoldStyle(GUIStyle style)
        {
            if (style == null) return false;
            return style.fontStyle == FontStyle.Bold || style.fontStyle == FontStyle.BoldAndItalic;
        }

        static float SanitizeFloat(float v) => float.IsFinite(v) ? v : 0f;
        static double SanitizeDouble(double v) => double.IsFinite(v) ? v : 0.0;

        // ── IMGUI / EditorGUI Recording Operations ───────────────────────────────────────────

        internal static void RecordLabel(string label, string text, string tooltip = "", bool bold = false)
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "label",
                Label = label ?? "",
                Text = text ?? "",
                Tooltip = tooltip ?? "",
                Enabled = GUI.enabled,
                Bold = bold,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordLabel(GUIContent label, GUIContent text, GUIStyle style = null)
        {
            string l = LabelText(label);
            string t = LabelText(text);
            string tip = !string.IsNullOrEmpty(LabelTooltip(label)) ? LabelTooltip(label) : LabelTooltip(text);
            RecordLabel(l, t, tip, IsBoldStyle(style));
        }

        internal static void RecordHeader(string text)
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "header",
                Text = text ?? "",
                Enabled = GUI.enabled,
                Bold = true,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordHelpBox(string message, MessageType type)
        {
            string msgType = type switch
            {
                MessageType.Warning => "warning",
                MessageType.Error => "error",
                _ => "info",
            };
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "help_box",
                Text = message ?? "",
                MessageType = msgType,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordSpace(float pixels)
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "space",
                Value = JsonValue.Create(SanitizeFloat(pixels)),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordSeparator()
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "separator",
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordBeginHorizontal() => EmitLayoutMarker("horizontal_begin");
        internal static void RecordEndHorizontal() => EmitLayoutMarker("horizontal_end");
        internal static void RecordBeginVertical() => EmitLayoutMarker("vertical_begin");
        internal static void RecordEndVertical() => EmitLayoutMarker("vertical_end");
        internal static void RecordBeginScrollView() => EmitLayoutMarker("scroll_begin");
        internal static void RecordEndScrollView() => EmitLayoutMarker("scroll_end");

        internal static void RecordBeginDisabled(bool disabled)
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "disabled_begin",
                Value = JsonValue.Create(disabled),
                Enabled = !disabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordEndDisabled() => EmitLayoutMarker("disabled_end");

        static void EmitLayoutMarker(string kind)
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = kind,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static bool RecordButton(GUIContent content) =>
            RecordButton(LabelText(content), LabelTooltip(content));

        internal static bool RecordButton(string text, string tooltip = "")
        {
            string id = NextId();
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "button",
                Label = text ?? "",
                Text = text ?? "",
                Tooltip = tooltip ?? "",
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            if (GUI.enabled && TryConsumeEvent(id, out var ev)
                && (string.Equals(ev.Kind, "click", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ev.Kind, "change", StringComparison.OrdinalIgnoreCase)))
            {
                MarkChanged();
                return true;
            }
            return false;
        }

        internal static bool RecordToggle(GUIContent label, bool value) =>
            RecordToggle(LabelText(label), value, LabelTooltip(label));

        internal static bool RecordToggle(string label, bool value, string tooltip = "")
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadBool(ev.Value, out bool next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "toggle",
                Label = label ?? "",
                Tooltip = tooltip ?? "",
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static int RecordInt(GUIContent label, int value) =>
            RecordInt(LabelText(label), value, LabelTooltip(label));

        internal static int RecordInt(string label, int value, string tooltip = "")
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadInt(ev.Value, out int next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "int",
                Label = label ?? "",
                Tooltip = tooltip ?? "",
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static long RecordLong(GUIContent label, long value)
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadLong(ev.Value, out long next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "int",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static float RecordFloat(GUIContent label, float value) =>
            RecordFloat(LabelText(label), value, LabelTooltip(label));

        internal static float RecordFloat(string label, float value, string tooltip = "")
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadFloat(ev.Value, out float next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "float",
                Label = label ?? "",
                Tooltip = tooltip ?? "",
                Value = JsonValue.Create(SanitizeFloat(value)),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static double RecordDouble(GUIContent label, double value)
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadDouble(ev.Value, out double next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "float",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = JsonValue.Create(SanitizeDouble(value)),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static float RecordSlider(GUIContent label, float value, float leftValue, float rightValue) =>
            RecordSlider(LabelText(label), value, leftValue, rightValue, LabelTooltip(label));

        internal static float RecordSlider(string label, float value, float leftValue, float rightValue, string tooltip = "")
        {
            string id = NextId();
            float lo = Mathf.Min(leftValue, rightValue);
            float hi = Mathf.Max(leftValue, rightValue);
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadFloat(ev.Value, out float next))
            {
                value = Mathf.Clamp(next, lo, hi);
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "slider",
                Label = label ?? "",
                Tooltip = tooltip ?? "",
                Value = JsonValue.Create(SanitizeFloat(value)),
                Min = SanitizeDouble(lo),
                Max = SanitizeDouble(hi),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static int RecordIntSlider(GUIContent label, int value, int leftValue, int rightValue) =>
            RecordIntSlider(LabelText(label), value, leftValue, rightValue, LabelTooltip(label));

        internal static int RecordIntSlider(string label, int value, int leftValue, int rightValue, string tooltip = "")
        {
            string id = NextId();
            int lo = Math.Min(leftValue, rightValue);
            int hi = Math.Max(leftValue, rightValue);
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadInt(ev.Value, out int next))
            {
                value = Math.Clamp(next, lo, hi);
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "int_slider",
                Label = label ?? "",
                Tooltip = tooltip ?? "",
                Value = JsonValue.Create(value),
                Min = lo,
                Max = hi,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static string RecordText(GUIContent label, string value, bool multiline = false) =>
            RecordText(LabelText(label), value, multiline, LabelTooltip(label));

        internal static string RecordText(string label, string value, bool multiline = false, string tooltip = "")
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadString(ev.Value, out string next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = multiline ? "text_area" : "text",
                Label = label ?? "",
                Tooltip = tooltip ?? "",
                Value = JsonValue.Create(value ?? ""),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value ?? "";
        }

        internal static Vector2 RecordVector2(GUIContent label, Vector2 value)
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadVector2(ev.Value, out var next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "vector2",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = new JsonObject { ["x"] = SanitizeFloat(value.x), ["y"] = SanitizeFloat(value.y) },
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static Vector3 RecordVector3(GUIContent label, Vector3 value)
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadVector3(ev.Value, out var next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "vector3",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = new JsonObject
                {
                    ["x"] = SanitizeFloat(value.x),
                    ["y"] = SanitizeFloat(value.y),
                    ["z"] = SanitizeFloat(value.z),
                },
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static Vector4 RecordVector4(GUIContent label, Vector4 value)
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadVector4(ev.Value, out var next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "vector4",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = new JsonObject
                {
                    ["x"] = SanitizeFloat(value.x),
                    ["y"] = SanitizeFloat(value.y),
                    ["z"] = SanitizeFloat(value.z),
                    ["w"] = SanitizeFloat(value.w),
                },
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static Color RecordColor(GUIContent label, Color value)
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadColor(ev.Value, out var next))
            {
                value = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "color",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = new JsonObject
                {
                    ["r"] = SanitizeFloat(value.r),
                    ["g"] = SanitizeFloat(value.g),
                    ["b"] = SanitizeFloat(value.b),
                    ["a"] = SanitizeFloat(value.a),
                },
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static int RecordPopup(GUIContent label, int selectedIndex, string[] options, bool isEnum = false)
        {
            string id = NextId();
            options ??= Array.Empty<string>();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadInt(ev.Value, out int next))
            {
                if (options.Length == 0 || (next >= 0 && next < options.Length))
                {
                    selectedIndex = next;
                    MarkChanged();
                }
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = isEnum ? "enum_popup" : "popup",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = JsonValue.Create(selectedIndex),
                Options = options,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return selectedIndex;
        }

        internal static int RecordPopup(GUIContent label, int selectedIndex, GUIContent[] options, bool isEnum = false)
        {
            var names = new string[options?.Length ?? 0];
            for (int i = 0; i < names.Length; i++)
                names[i] = options[i]?.text ?? "";
            return RecordPopup(label, selectedIndex, names, isEnum);
        }

        internal static int RecordMask(GUIContent label, int mask, string[] options)
        {
            string id = NextId();
            options ??= Array.Empty<string>();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadInt(ev.Value, out int next))
            {
                mask = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "mask",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = JsonValue.Create(mask),
                Options = options,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return mask;
        }

        internal static Object RecordObjectField(GUIContent label, Object obj, Type objType)
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev))
            {
                if (ev.Value == null)
                {
                    obj = null;
                    MarkChanged();
                }
                else if (ev.Value is JsonObject asset && TryReadString(asset["assetPath"], out string path))
                {
                    var found = AssetDatabase.LoadAssetAtPath(path, objType ?? typeof(Object));
                    if (found != null && (objType == null || objType.IsInstanceOfType(found)))
                    {
                        obj = found;
                        MarkChanged();
                    }
                }
                else if (TryReadInt(ev.Value, out int instanceId))
                {
                    var found = instanceId == 0 ? null : ObjectRegistry.FindById(instanceId);
                    if (found == null || objType == null || objType.IsInstanceOfType(found))
                    {
                        obj = found;
                        MarkChanged();
                    }
                }
            }
            bool alive = obj != null && !obj.m_Destroyed;
            var valObj = new JsonObject
            {
                ["name"] = alive ? (obj.name ?? "") : "",
                ["instanceId"] = alive ? obj.GetInstanceID() : 0,
                ["missing"] = obj != null && obj.m_Destroyed,
            };
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "object_field",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = valObj,
                ObjectType = objType?.Name ?? "Object",
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return obj;
        }

        internal static bool RecordFoldout(GUIContent label, bool foldout, bool isHeaderGroup)
        {
            string id = NextId();
            if (TryConsumeEvent(id, out var ev) && TryReadBool(ev.Value, out bool next))
            {
                foldout = next;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "foldout_begin",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Value = JsonValue.Create(foldout),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            // Non-header EditorGUI.Foldout has no matching EndFoldout call in IMGUI,
            // so close immediately to avoid swallowing subsequent sibling controls when collapsed.
            if (!isHeaderGroup)
                EmitLayoutMarker("foldout_end");
            return foldout;
        }

        internal static void RecordEndFoldoutHeaderGroup() => EmitLayoutMarker("foldout_end");

        // ── UI Toolkit VisualElement Tree Walker ─────────────────────────────────────────────

        internal static List<GuiStreamCommand> RecordVisualElement(
            VisualElement root,
            SerializedObject serializedObject,
            int scopeId,
            IReadOnlyList<GuiStreamEvent> events,
            out bool changed)
        {
            return Record(scopeId, events, () =>
            {
                if (root == null) return;
                if (serializedObject != null) serializedObject.UpdateIfRequiredOrScript();
                WalkVisualElement(root, serializedObject);
                if (serializedObject != null && (GUI.changed || (s_Current != null && s_Current.GuiChanged)))
                    serializedObject.ApplyModifiedProperties();
            }, out changed);
        }

        static bool IsElementHidden(VisualElement el)
        {
            if (el == null || !el.visible) return true;
            var disp = el.style.display;
            if (disp.keyword == StyleKeyword.Undefined && disp.value == DisplayStyle.None) return true;
            return false;
        }

        static void WalkVisualElement(VisualElement el, SerializedObject serializedObject)
        {
            if (IsElementHidden(el)) return;

            bool prevEnabled = GUI.enabled;
            GUI.enabled = prevEnabled && el.enabledSelf;
            try
            {
                switch (el)
                {
                    case Button btn:
                    {
                        if (RecordButton(btn.text ?? "", btn.tooltip ?? ""))
                        {
                            btn.clickable?.SimulateSingleClick(null);
                            MarkChanged();
                        }
                        return;
                    }
                    case Foldout foldout:
                    {
                        string id = NextId();
                        bool open = foldout.value;
                        if (TryConsumeEvent(id, out var ev) && TryReadBool(ev.Value, out bool next))
                        {
                            foldout.value = next;
                            open = foldout.value;
                            MarkChanged();
                        }
                        Emit(new GuiStreamCommand
                        {
                            Id = id,
                            Kind = "foldout_begin",
                            Label = foldout.text ?? "",
                            Tooltip = foldout.tooltip ?? "",
                            Value = JsonValue.Create(open),
                            Enabled = GUI.enabled,
                            Indent = EditorGUI.indentLevel,
                        });
                        for (int i = 0; i < foldout.childCount; i++)
                            WalkVisualElement(foldout[i], serializedObject);
                        EmitLayoutMarker("foldout_end");
                        return;
                    }
                    case Toggle toggle:
                    {
                        string lbl = !string.IsNullOrEmpty(toggle.label) ? toggle.label : (toggle.text ?? "");
                        bool next = RecordToggle(lbl, toggle.value, toggle.tooltip ?? "");
                        if (next != toggle.value)
                        {
                            toggle.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case HelpBox helpBox:
                    {
                        var mt = helpBox.messageType switch
                        {
                            HelpBoxMessageType.Warning => MessageType.Warning,
                            HelpBoxMessageType.Error => MessageType.Error,
                            _ => MessageType.Info,
                        };
                        RecordHelpBox(helpBox.text ?? "", mt);
                        return;
                    }
                    case Slider slider:
                    {
                        float next = RecordSlider(slider.label ?? "", slider.value, slider.lowValue, slider.highValue, slider.tooltip ?? "");
                        if (!Mathf.Approximately(next, slider.value))
                        {
                            slider.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case SliderInt sliderInt:
                    {
                        int next = RecordIntSlider(sliderInt.label ?? "", sliderInt.value, sliderInt.lowValue, sliderInt.highValue, sliderInt.tooltip ?? "");
                        if (next != sliderInt.value)
                        {
                            sliderInt.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case FloatField floatField:
                    {
                        float next = RecordFloat(floatField.label ?? "", floatField.value, floatField.tooltip ?? "");
                        if (!Mathf.Approximately(next, floatField.value))
                        {
                            floatField.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case DoubleField doubleField:
                    {
                        double next = RecordDouble(new GUIContent(doubleField.label ?? "", doubleField.tooltip ?? ""), doubleField.value);
                        if (next != doubleField.value)
                        {
                            doubleField.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case IntegerField intField:
                    {
                        int next = RecordInt(intField.label ?? "", intField.value, intField.tooltip ?? "");
                        if (next != intField.value)
                        {
                            intField.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case LongField longField:
                    {
                        long next = RecordLong(new GUIContent(longField.label ?? "", longField.tooltip ?? ""), longField.value);
                        if (next != longField.value)
                        {
                            longField.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case TextField textField:
                    {
                        string next = RecordText(textField.label ?? "", textField.value ?? "", textField.multiline, textField.tooltip ?? "");
                        if (!string.Equals(next, textField.value, StringComparison.Ordinal))
                        {
                            textField.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case Vector2Field v2Field:
                    {
                        var next = RecordVector2(new GUIContent(v2Field.label ?? "", v2Field.tooltip ?? ""), v2Field.value);
                        if (next != v2Field.value)
                        {
                            v2Field.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case Vector3Field v3Field:
                    {
                        var next = RecordVector3(new GUIContent(v3Field.label ?? "", v3Field.tooltip ?? ""), v3Field.value);
                        if (next != v3Field.value)
                        {
                            v3Field.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case Vector4Field v4Field:
                    {
                        var next = RecordVector4(new GUIContent(v4Field.label ?? "", v4Field.tooltip ?? ""), v4Field.value);
                        if (next != v4Field.value)
                        {
                            v4Field.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case ColorField colorField:
                    {
                        var next = RecordColor(new GUIContent(colorField.label ?? "", colorField.tooltip ?? ""), colorField.value);
                        if (next != colorField.value)
                        {
                            colorField.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case EnumField enumField:
                    {
                        var curVal = enumField.value;
                        if (curVal != null)
                        {
                            var enumType = curVal.GetType();
                            var values = Enum.GetValues(enumType);
                            var names = Enum.GetNames(enumType);
                            int curIdx = 0;
                            for (int i = 0; i < values.Length; i++)
                            {
                                if (Equals(values.GetValue(i), curVal)) { curIdx = i; break; }
                            }
                            int nextIdx = RecordPopup(new GUIContent(enumField.label ?? "", enumField.tooltip ?? ""), curIdx, names, isEnum: true);
                            if (nextIdx != curIdx && nextIdx >= 0 && nextIdx < values.Length)
                            {
                                enumField.value = (Enum)values.GetValue(nextIdx);
                                MarkChanged();
                            }
                        }
                        return;
                    }
                    case DropdownField dropdownField:
                    {
                        var choices = dropdownField.choices;
                        var names = choices != null ? new string[choices.Count] : Array.Empty<string>();
                        for (int i = 0; i < names.Length; i++) names[i] = choices[i] ?? "";
                        int nextIdx = RecordPopup(new GUIContent(dropdownField.label ?? "", dropdownField.tooltip ?? ""), dropdownField.index, names, isEnum: false);
                        if (nextIdx != dropdownField.index && nextIdx >= 0 && nextIdx < names.Length)
                        {
                            dropdownField.index = nextIdx;
                            MarkChanged();
                        }
                        return;
                    }
                    case ObjectField objField:
                    {
                        var next = RecordObjectField(new GUIContent(objField.label ?? "", objField.tooltip ?? ""), objField.value, objField.objectType);
                        if (next != objField.value)
                        {
                            objField.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case PropertyField propField:
                    {
                        if (propField.childCount > 0)
                        {
                            for (int i = 0; i < propField.childCount; i++)
                                WalkVisualElement(propField[i], serializedObject);
                            return;
                        }
                        var so = propField.serializedObject ?? serializedObject;
                        if (so != null && !string.IsNullOrEmpty(propField.bindingPath))
                        {
                            var prop = so.FindProperty(propField.bindingPath);
                            if (prop != null)
                            {
                                GUIContent lbl = string.IsNullOrEmpty(propField.label) ? null : new GUIContent(propField.label);
                                EditorGUILayout.PropertyField(prop, lbl, includeChildren: true);
                            }
                        }
                        return;
                    }
                    case IMGUIContainer imgui:
                    {
                        imgui.onGUIHandler?.Invoke();
                        return;
                    }
                    case ScrollView scrollView:
                    {
                        RecordBeginScrollView();
                        for (int i = 0; i < scrollView.childCount; i++)
                            WalkVisualElement(scrollView[i], serializedObject);
                        RecordEndScrollView();
                        return;
                    }
                    case Label lbl:
                    {
                        RecordLabel("", lbl.text ?? "", lbl.tooltip ?? "", bold: false);
                        return;
                    }
                    default:
                    {
                        bool isRow = el.style.flexDirection.keyword == StyleKeyword.Undefined
                            && el.style.flexDirection.value == FlexDirection.Row;
                        if (isRow) RecordBeginHorizontal();
                        for (int i = 0; i < el.childCount; i++)
                            WalkVisualElement(el[i], serializedObject);
                        if (isRow) RecordEndHorizontal();
                        return;
                    }
                }
            }
            finally
            {
                GUI.enabled = prevEnabled;
            }
        }

        // ── JSON Event Value Readers ─────────────────────────────────────────────────────────

        static bool TryReadBool(JsonNode node, out bool result)
        {
            result = false;
            if (node is JsonValue v && v.TryGetValue<bool>(out result)) return true;
            return false;
        }

        static bool TryReadInt(JsonNode node, out int result)
        {
            result = 0;
            if (node is JsonValue v)
            {
                if (v.TryGetValue<int>(out result)) return true;
                if (v.TryGetValue<long>(out long l)) { result = (int)Math.Clamp(l, int.MinValue, int.MaxValue); return true; }
                if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) { result = (int)Math.Round(d); return true; }
            }
            return false;
        }

        static bool TryReadLong(JsonNode node, out long result)
        {
            result = 0;
            if (node is JsonValue v)
            {
                if (v.TryGetValue<long>(out result)) return true;
                if (v.TryGetValue<int>(out int i)) { result = i; return true; }
                if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) { result = (long)Math.Round(d); return true; }
            }
            return false;
        }

        static bool TryReadFloat(JsonNode node, out float result)
        {
            result = 0f;
            if (node is JsonValue v)
            {
                if (v.TryGetValue<float>(out result) && float.IsFinite(result)) return true;
                if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) { result = (float)d; return float.IsFinite(result); }
                if (v.TryGetValue<int>(out int i)) { result = i; return true; }
            }
            return false;
        }

        static bool TryReadDouble(JsonNode node, out double result)
        {
            result = 0.0;
            if (node is JsonValue v)
            {
                if (v.TryGetValue<double>(out result) && double.IsFinite(result)) return true;
                if (v.TryGetValue<float>(out float f) && float.IsFinite(f)) { result = f; return true; }
                if (v.TryGetValue<long>(out long l)) { result = l; return true; }
            }
            return false;
        }

        static bool TryReadString(JsonNode node, out string result)
        {
            result = "";
            if (node == null) return true;
            if (node is JsonValue v && v.TryGetValue<string>(out result)) return true;
            result = node.ToJsonString();
            return true;
        }

        static bool TryReadVector2(JsonNode node, out Vector2 result)
        {
            result = Vector2.zero;
            if (node is JsonObject obj)
            {
                if (TryReadFloat(obj["x"], out float x) && TryReadFloat(obj["y"], out float y))
                {
                    result = new Vector2(x, y);
                    return true;
                }
            }
            else if (node is JsonArray arr && arr.Count == 2
                && TryReadFloat(arr[0], out float ax) && TryReadFloat(arr[1], out float ay))
            {
                result = new Vector2(ax, ay);
                return true;
            }
            return false;
        }

        static bool TryReadVector3(JsonNode node, out Vector3 result)
        {
            result = Vector3.zero;
            if (node is JsonObject obj)
            {
                if (TryReadFloat(obj["x"], out float x) && TryReadFloat(obj["y"], out float y) && TryReadFloat(obj["z"], out float z))
                {
                    result = new Vector3(x, y, z);
                    return true;
                }
            }
            else if (node is JsonArray arr && arr.Count == 3
                && TryReadFloat(arr[0], out float ax) && TryReadFloat(arr[1], out float ay) && TryReadFloat(arr[2], out float az))
            {
                result = new Vector3(ax, ay, az);
                return true;
            }
            return false;
        }

        static bool TryReadVector4(JsonNode node, out Vector4 result)
        {
            result = Vector4.zero;
            if (node is JsonObject obj)
            {
                if (TryReadFloat(obj["x"], out float x) && TryReadFloat(obj["y"], out float y)
                    && TryReadFloat(obj["z"], out float z) && TryReadFloat(obj["w"], out float w))
                {
                    result = new Vector4(x, y, z, w);
                    return true;
                }
            }
            else if (node is JsonArray arr && arr.Count == 4
                && TryReadFloat(arr[0], out float ax) && TryReadFloat(arr[1], out float ay)
                && TryReadFloat(arr[2], out float az) && TryReadFloat(arr[3], out float aw))
            {
                result = new Vector4(ax, ay, az, aw);
                return true;
            }
            return false;
        }

        static bool TryReadColor(JsonNode node, out Color result)
        {
            result = Color.white;
            if (node is JsonObject obj)
            {
                if (TryReadFloat(obj["r"], out float r) && TryReadFloat(obj["g"], out float g) && TryReadFloat(obj["b"], out float b))
                {
                    float a = TryReadFloat(obj["a"], out float av) ? av : 1f;
                    result = new Color(r, g, b, a);
                    return true;
                }
            }
            else if (node is JsonArray arr && (arr.Count == 3 || arr.Count == 4)
                && TryReadFloat(arr[0], out float ar) && TryReadFloat(arr[1], out float ag) && TryReadFloat(arr[2], out float ab))
            {
                float aa = arr.Count == 4 && TryReadFloat(arr[3], out float aav) ? aav : 1f;
                result = new Color(ar, ag, ab, aa);
                return true;
            }
            return false;
        }
    }
}
