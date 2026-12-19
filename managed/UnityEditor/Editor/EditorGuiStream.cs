using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEditor.Toolbars;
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

    internal sealed class GuiStreamTexture
    {
        internal ulong Handle;
        internal uint Width;
        internal uint Height;
        internal float U0;
        internal float V0;
        internal float U1;
        internal float V1;
        internal float R = 1f;
        internal float G = 1f;
        internal float B = 1f;
        internal float A = 1f;
        internal byte ChannelMask = 6;
        internal byte MipLevel;
    }

    internal sealed class GuiStreamMesh
    {
        internal Vector2[] Positions;
        internal Color32[] Colors;
        internal int[] Indices;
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
        internal Rect? Rect;
        internal Rect? LayoutRect;
        internal bool FromMixedLayoutPromotion;
        internal GuiStreamTexture Texture;
        internal Color? Color;
        internal Color? StrokeColor;
        internal float Thickness = 1f;
        internal float[] Points;
        internal Vector4 CornerRadii;
        internal float FontSize;
        internal byte TextAlign = 3; // MiddleLeft
        internal bool Italic;
        internal bool Wrap;
        internal Vector4? BorderWidths;
        internal Color[] BorderColors;
        internal GuiStreamMesh Mesh;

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
            if (Rect.HasValue)
            {
                var r = Rect.Value;
                obj["rect"] = new JsonArray { r.x, r.y, r.width, r.height };
            }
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
        internal sealed class RecordingFrame
        {
            internal readonly List<GuiStreamCommand> Commands = new List<GuiStreamCommand>(32);
            internal readonly Dictionary<string, GuiStreamEvent> Events = new Dictionary<string, GuiStreamEvent>(StringComparer.Ordinal);
            internal readonly HashSet<ulong> PublishedTextureHandles = new HashSet<ulong>();
            internal readonly Stack<bool> HorizontalIsToolbar = new Stack<bool>();
            internal readonly Stack<bool> VerticalIsBox = new Stack<bool>();
            internal int NextControlIndex;
            internal bool GuiChanged;
            internal bool OwnsGuiSession;
            internal bool HasPositionedCommands;
            internal bool SkipAutoCanvasWrap;
            internal int ExplicitRectDepth;
            internal Rect? LastPositionedRect;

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
            internal float PrevViewWidth;
            internal float PrevStreamViewWidth;
            internal float PrevLayoutCursorY;
            internal bool PrevHasCompletedLayoutPass;
            internal int PrevActiveScopeId;
            internal Rect? PrevPendingLayoutRect;
            internal GUILayoutUtility.OuterLayout PrevOuterLayout;
        }

        [ThreadStatic] static Stack<RecordingFrame> s_Frames;
        [ThreadStatic] static RecordingFrame s_Current;
        [ThreadStatic] static int s_SuppressDepth;
        [ThreadStatic] static float s_CurrentWindowWidth;
        [ThreadStatic] static float s_CurrentWindowHeight;

        internal static void SetCurrentWindowSize(float width, float height)
        {
            s_CurrentWindowWidth = width;
            s_CurrentWindowHeight = height;
            Unbound.Runtime.EditorGuiStream.CurrentViewWidth = width;
        }

        internal static float CurrentViewWidth =>
            s_CurrentWindowWidth >= 64f ? s_CurrentWindowWidth : 340f;

        internal static bool ShouldUseExplicitRect(Rect position)
        {
            var f = s_Current;
            if (f == null) return false;
            if (!float.IsFinite(position.x) || !float.IsFinite(position.y)
                || !float.IsFinite(position.width) || !float.IsFinite(position.height)
                || position.width <= 0.5f || position.height <= 0.5f)
                return false;
            if (f.ExplicitRectDepth > 0) return true;
            if (f.LastPositionedRect.HasValue)
            {
                var r = UnclipRect(position);
                if (f.LastPositionedRect.Value.Overlaps(r))
                    return true;
            }
            return false;
        }

        internal readonly struct ExplicitRectToken : IDisposable
        {
            readonly RecordingFrame m_Frame;
            internal ExplicitRectToken(RecordingFrame frame)
            {
                m_Frame = frame;
                if (frame != null) frame.ExplicitRectDepth++;
            }
            public void Dispose()
            {
                if (m_Frame != null && m_Frame.ExplicitRectDepth > 0)
                    m_Frame.ExplicitRectDepth--;
            }
        }

        internal static ExplicitRectToken ExplicitRectScope() => new ExplicitRectToken(s_Current);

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

        internal static void Begin(
            IReadOnlyList<GuiStreamEvent> events = null,
            int scopeId = 0,
            bool hasCompletedLayoutPass = false)
        {
            int effectiveScope = scopeId != 0 ? scopeId : 0x554E4244;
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
                PrevViewWidth = EditorGUIUtility.s_CurrentViewWidth,
                PrevStreamViewWidth = Unbound.Runtime.EditorGuiStream.CurrentViewWidth,
                PrevLayoutCursorY = Unbound.Runtime.EditorGuiStream.LayoutCursorY,
                PrevHasCompletedLayoutPass = Unbound.Runtime.EditorGuiStream.HasCompletedLayoutPass,
                PrevActiveScopeId = Unbound.Runtime.EditorGuiStream.ActiveScopeId,
                PrevPendingLayoutRect = Unbound.Runtime.EditorGuiStream.PendingLayoutRect,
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
                Unbound.Runtime.EditorGuiStream.HasCompletedLayoutPass = hasCompletedLayoutPass;
                Unbound.Runtime.EditorGuiStream.PendingLayoutRect = null;
                if (frame.OwnsGuiSession)
                {
                    Unbound.Runtime.EditorGuiStream.ActiveScopeId = effectiveScope;
                    Unbound.Runtime.EditorGuiStream.ResetMaterialTexturePool(effectiveScope);
                    GUIUtility.BeginGUI(skinMode: 1, instanceID: effectiveScope, useGUILayout: 1);
                }
                GUI.enabled = true;
                GUI.changed = false;
                EditorGUI.indentLevel = 0;
                EditorGUI.showMixedValue = false;
                EditorGUIUtility.wideMode = CurrentViewWidth > 330f;
                EditorGUIUtility.labelWidth = 0f;
                EditorGUIUtility.fieldWidth = 0f;
                EditorGUIUtility.currentViewWidth = CurrentViewWidth;
                Unbound.Runtime.EditorGuiStream.CurrentViewWidth = CurrentViewWidth;
                Unbound.Runtime.EditorGuiStream.LayoutCursorY = 0f;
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
            EditorGUIUtility.s_CurrentViewWidth = frame.PrevViewWidth;
            Unbound.Runtime.EditorGuiStream.CurrentViewWidth = frame.PrevStreamViewWidth;
            Unbound.Runtime.EditorGuiStream.LayoutCursorY = frame.PrevLayoutCursorY;
            Unbound.Runtime.EditorGuiStream.HasCompletedLayoutPass = frame.PrevHasCompletedLayoutPass;
            Unbound.Runtime.EditorGuiStream.ActiveScopeId = frame.PrevActiveScopeId;
            Unbound.Runtime.EditorGuiStream.PendingLayoutRect = frame.PrevPendingLayoutRect;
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
            bool flushTextures = frame.PublishedTextureHandles.Count > 0;
            bool wrapCanvases = frame.OwnsGuiSession && frame.HasPositionedCommands && !frame.SkipAutoCanvasWrap;

            try
            {
                if (frame.OwnsGuiSession)
                {
                    if (hadException) GUIUtility.EndGUIAfterException();
                    else GUIUtility.EndGUI(1);
                }
                if (flushTextures)
                {
                    try { GfxStream.Flush(); } catch { }
                }
            }
            finally
            {
                RestoreAmbientState(frame);
                s_Current = s_Frames != null && s_Frames.Count > 0 ? s_Frames.Pop() : null;
                SyncRuntimeFlags();
            }

            return wrapCanvases ? WrapPositionedRunsInCanvases(commands) : commands;
        }

        static bool RunLayoutPass(int effectiveScope, Action drawAction)
        {
            var prevEvent = Event.current;
            bool prevEnabled = GUI.enabled;
            bool prevChanged = GUI.changed;
            var prevColor = GUI.color;
            var prevContentColor = GUI.contentColor;
            var prevBackgroundColor = GUI.backgroundColor;
            int prevIndent = EditorGUI.indentLevel;
            bool prevMixed = EditorGUI.showMixedValue;
            bool prevWide = EditorGUIUtility.wideMode;
            float prevLabelW = EditorGUIUtility.labelWidth;
            float prevFieldW = EditorGUIUtility.fieldWidth;
            float prevViewW = EditorGUIUtility.s_CurrentViewWidth;
            float prevStreamW = Unbound.Runtime.EditorGuiStream.CurrentViewWidth;
            float prevCursorY = Unbound.Runtime.EditorGuiStream.LayoutCursorY;
            bool prevRecording = Unbound.Runtime.EditorGuiStream.IsRecording;
            bool prevLayoutActive = Unbound.Runtime.EditorGuiStream.IsLayoutStreamActive;
            bool prevHasLayout = Unbound.Runtime.EditorGuiStream.HasCompletedLayoutPass;
            bool prevMeasuring = Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass;
            var prevPendingRect = Unbound.Runtime.EditorGuiStream.PendingLayoutRect;
            var prevOuterLayout = GUILayoutUtility.SaveOuter();

            try
            {
                Unbound.Runtime.EditorGuiStream.IsRecording = false;
                Unbound.Runtime.EditorGuiStream.IsLayoutStreamActive = false;
                Unbound.Runtime.EditorGuiStream.HasCompletedLayoutPass = false;
                Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass = true;
                Unbound.Runtime.EditorGuiStream.PendingLayoutRect = null;

                Event.current = new Event { type = EventType.Layout };
                GUIUtility.BeginGUI(skinMode: 1, instanceID: effectiveScope, useGUILayout: 1);
                GUI.enabled = true;
                GUI.changed = false;
                EditorGUI.indentLevel = 0;
                EditorGUI.showMixedValue = false;
                EditorGUIUtility.wideMode = CurrentViewWidth > 330f;
                EditorGUIUtility.labelWidth = 0f;
                EditorGUIUtility.fieldWidth = 0f;
                EditorGUIUtility.currentViewWidth = CurrentViewWidth;
                Unbound.Runtime.EditorGuiStream.CurrentViewWidth = CurrentViewWidth;
                Unbound.Runtime.EditorGuiStream.LayoutCursorY = 0f;

                bool exited = false;
                try
                {
                    drawAction();
                }
                catch (Exception ex) when (GUIUtility.IsExitGUIException(ex))
                {
                    exited = true;
                }
                catch
                {
                    GUIUtility.EndGUIAfterException();
                    throw;
                }

                if (exited)
                {
                    GUIUtility.EndGUIAfterException();
                    return false;
                }

                GUILayoutUtility.LayoutFromContainer(CurrentViewWidth, float.NaN);
                // layoutType: 0 preserves the container-width layout computed above.
                GUIUtility.EndGUI(0);
                return true;
            }
            finally
            {
                GUILayoutUtility.RestoreOuter(prevOuterLayout);
                Event.current = prevEvent;
                GUI.enabled = prevEnabled;
                GUI.changed = prevChanged;
                GUI.color = prevColor;
                GUI.contentColor = prevContentColor;
                GUI.backgroundColor = prevBackgroundColor;
                EditorGUI.indentLevel = prevIndent;
                EditorGUI.showMixedValue = prevMixed;
                EditorGUIUtility.wideMode = prevWide;
                EditorGUIUtility.labelWidth = prevLabelW;
                EditorGUIUtility.fieldWidth = prevFieldW;
                EditorGUIUtility.s_CurrentViewWidth = prevViewW;
                Unbound.Runtime.EditorGuiStream.CurrentViewWidth = prevStreamW;
                Unbound.Runtime.EditorGuiStream.LayoutCursorY = prevCursorY;
                Unbound.Runtime.EditorGuiStream.IsRecording = prevRecording;
                Unbound.Runtime.EditorGuiStream.IsLayoutStreamActive = prevLayoutActive;
                Unbound.Runtime.EditorGuiStream.HasCompletedLayoutPass = prevHasLayout;
                Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass = prevMeasuring;
                Unbound.Runtime.EditorGuiStream.PendingLayoutRect = prevPendingRect;
            }
        }

        internal static List<GuiStreamCommand> Record(
            int scopeId,
            IReadOnlyList<GuiStreamEvent> events,
            Action drawAction,
            out bool guiChanged,
            bool runLayoutPass = true)
        {
            int effectiveScope = scopeId != 0 ? scopeId : 0x554E4244;
            bool layoutCompleted = false;
            if (runLayoutPass && s_Current == null && drawAction != null)
            {
                layoutCompleted = RunLayoutPass(effectiveScope, drawAction);
            }

            Begin(events, scopeId, hasCompletedLayoutPass: layoutCompleted);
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

        internal static string NextId()
        {
            var f = s_Current;
            return $"ctrl_{f.NextControlIndex++}";
        }

        internal static bool TryConsumeEvent(string id, out GuiStreamEvent ev)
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

        internal static void MarkSkipAutoCanvasWrap()
        {
            if (s_Current != null) s_Current.SkipAutoCanvasWrap = true;
        }

        internal static void Emit(GuiStreamCommand cmd)
        {
            var pendingLayout = Unbound.Runtime.EditorGuiStream.PendingLayoutRect;
            Unbound.Runtime.EditorGuiStream.PendingLayoutRect = null;
            var f = s_Current;
            if (f == null || cmd == null) return;
            if (!cmd.LayoutRect.HasValue && pendingLayout.HasValue)
                cmd.LayoutRect = UnclipRect(pendingLayout.Value);
            f.Commands.Add(cmd);
            if (cmd.Rect.HasValue)
            {
                var r = cmd.Rect.Value;
                if (f.LastPositionedRect.HasValue)
                {
                    var prev = f.LastPositionedRect.Value;
                    float x0 = MathF.Min(prev.xMin, r.xMin);
                    float y0 = MathF.Min(prev.yMin, r.yMin);
                    float x1 = MathF.Max(prev.xMax, r.xMax);
                    float y1 = MathF.Max(prev.yMax, r.yMax);
                    f.LastPositionedRect = new Rect(x0, y0, x1 - x0, y1 - y0);
                }
                else
                {
                    f.LastPositionedRect = r;
                }
            }
            else if (cmd.Kind != "clip_begin" && cmd.Kind != "clip_end")
            {
                f.LastPositionedRect = null;
            }
        }

        internal static void MarkChanged()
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

        static Rect? ResolveExplicitRect(Rect? position)
        {
            if (position.HasValue)
            {
                if (ShouldUseExplicitRect(position.Value))
                {
                    MarkHasPositioned();
                    return UnclipRect(position.Value);
                }
                Unbound.Runtime.EditorGuiStream.PendingLayoutRect = position.Value;
            }
            return null;
        }

        internal static void RecordHelpBox(string message, MessageType type, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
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

        internal static void RecordBeginHorizontal(GUIStyle style = null)
        {
            bool isToolbar = style != null
                && !string.IsNullOrEmpty(style.name)
                && style.name.IndexOf("toolbar", StringComparison.OrdinalIgnoreCase) >= 0;
            s_Current?.HorizontalIsToolbar.Push(isToolbar);
            EmitLayoutMarker(isToolbar ? "toolbar_begin" : "horizontal_begin");
        }

        internal static void RecordEndHorizontal()
        {
            bool isToolbar = s_Current != null && s_Current.HorizontalIsToolbar.Count > 0
                && s_Current.HorizontalIsToolbar.Pop();
            EmitLayoutMarker(isToolbar ? "toolbar_end" : "horizontal_end");
        }

        internal static void RecordBeginToolbar() => EmitLayoutMarker("toolbar_begin");
        internal static void RecordEndToolbar() => EmitLayoutMarker("toolbar_end");

        internal static void RecordBeginPopupCard(string title)
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "popup_card_begin",
                Label = title ?? "",
                Text = title ?? "",
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordEndPopupCard() => EmitLayoutMarker("popup_card_end");

        /// <summary>Records an embedded IMGUI block (such as an IMGUIContainer inside UI Toolkit)
        /// sharing the active frame's deterministic control IDs and events, while wrapping any
        /// explicit-rect runs emitted inside that block into local canvases.</summary>
        internal static void RecordNestedImGuiBlock(float width, float height, Action drawAction)
        {
            var outer = s_Current;
            if (outer == null || drawAction == null) return;
            float prevWinW = s_CurrentWindowWidth;
            float prevWinH = s_CurrentWindowHeight;
            float prevViewW = EditorGUIUtility.s_CurrentViewWidth;
            float prevStreamW = Unbound.Runtime.EditorGuiStream.CurrentViewWidth;
            float prevCursorY = Unbound.Runtime.EditorGuiStream.LayoutCursorY;
            bool prevHasPos = outer.HasPositionedCommands;
            int prevExplicit = outer.ExplicitRectDepth;
            var prevLastPos = outer.LastPositionedRect;
            int startIdx = outer.Commands.Count;

            float effW = float.IsFinite(width) && width >= 48f ? width : CurrentViewWidth;
            float effH = float.IsFinite(height) && height >= 16f ? height : 200f;
            s_CurrentWindowWidth = effW;
            s_CurrentWindowHeight = effH;
            EditorGUIUtility.currentViewWidth = effW;
            Unbound.Runtime.EditorGuiStream.CurrentViewWidth = effW;
            Unbound.Runtime.EditorGuiStream.LayoutCursorY = 0f;
            outer.HasPositionedCommands = false;
            outer.ExplicitRectDepth = 0;
            outer.LastPositionedRect = null;

            try
            {
                drawAction();
            }
            catch (Exception ex) when (GUIUtility.IsExitGUIException(ex))
            {
            }
            finally
            {
                bool nestedHasPos = outer.HasPositionedCommands;
                s_CurrentWindowWidth = prevWinW;
                s_CurrentWindowHeight = prevWinH;
                EditorGUIUtility.s_CurrentViewWidth = prevViewW;
                Unbound.Runtime.EditorGuiStream.CurrentViewWidth = prevStreamW;
                Unbound.Runtime.EditorGuiStream.LayoutCursorY = prevCursorY;
                outer.HasPositionedCommands = prevHasPos;
                outer.ExplicitRectDepth = prevExplicit;
                outer.LastPositionedRect = prevLastPos;

                if (nestedHasPos && outer.Commands.Count > startIdx)
                {
                    var slice = outer.Commands.GetRange(startIdx, outer.Commands.Count - startIdx);
                    outer.Commands.RemoveRange(startIdx, outer.Commands.Count - startIdx);
                    var wrapped = WrapPositionedRunsInCanvases(slice);
                    outer.Commands.AddRange(wrapped);
                }
            }
        }

        internal static void RecordBeginVertical(GUIStyle style = null)
        {
            bool isBox = style != null
                && !string.IsNullOrEmpty(style.name)
                && (style.name.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0
                    || style.name.IndexOf("helpbox", StringComparison.OrdinalIgnoreCase) >= 0);
            s_Current?.VerticalIsBox.Push(isBox);
            EmitLayoutMarker(isBox ? "box_begin" : "vertical_begin");
        }

        internal static void RecordEndVertical()
        {
            bool isBox = s_Current != null && s_Current.VerticalIsBox.Count > 0
                && s_Current.VerticalIsBox.Pop();
            EmitLayoutMarker(isBox ? "box_end" : "vertical_end");
        }
        internal static void RecordBeginScrollView() => EmitLayoutMarker("scroll_begin");
        internal static void RecordEndScrollView() => EmitLayoutMarker("scroll_end");

        // ── Texture Publishing & Positioned Canvas Helpers ──────────────────────────────────

        internal static GuiStreamTexture PublishTexture(
            Texture image,
            Rect uvRect,
            Color tint,
            byte channelMask,
            float mipLevel)
        {
            if (image == null || image.m_Destroyed) return null;
            int w = image.width;
            int h = image.height;
            if (w <= 0 || h <= 0) return null;
            ulong handle = TextureHandles.Of(image);
            if (handle == 0) return null;

            var frame = s_Current;
            if (frame != null && frame.PublishedTextureHandles.Add(handle))
            {
                try
                {
                    GfxStream.PublishEditorPreview(handle, isRenderTarget: image is RenderTexture, isThumbnail: true);
                }
                catch { }
            }

            float u0 = SanitizeFloat(uvRect.xMin);
            float u1 = SanitizeFloat(uvRect.xMax);
            // Convert Unity bottom-up UV rect to top-down egui UV coordinates.
            float v0 = SanitizeFloat(1f - uvRect.yMax);
            float v1 = SanitizeFloat(1f - uvRect.yMin);
            byte mip = (byte)Math.Clamp(mipLevel > 0f ? (int)MathF.Round(mipLevel) : 0, 0, 15);
            return new GuiStreamTexture
            {
                Handle = handle,
                Width = (uint)w,
                Height = (uint)h,
                U0 = u0,
                V0 = v0,
                U1 = u1,
                V1 = v1,
                R = SanitizeFloat(Mathf.Clamp01(tint.r)),
                G = SanitizeFloat(Mathf.Clamp01(tint.g)),
                B = SanitizeFloat(Mathf.Clamp01(tint.b)),
                A = SanitizeFloat(Mathf.Clamp01(tint.a)),
                ChannelMask = channelMask,
                MipLevel = mip,
            };
        }

        internal static GuiStreamTexture PublishIcon(Texture image) =>
            image != null ? PublishTexture(image, new Rect(0f, 0f, 1f, 1f), Color.white, channelMask: 6, mipLevel: 0f) : null;

        static Rect UnclipRect(Rect local)
        {
            var abs = new Rect(local.position + GUIClip.Offset, local.size);
            var screen = GUIClip.ToScreen(abs);
            return new Rect(
                SanitizeFloat(screen.x),
                SanitizeFloat(screen.y),
                SanitizeFloat(MathF.Max(0f, screen.width)),
                SanitizeFloat(MathF.Max(0f, screen.height)));
        }

        static Vector2 UnclipPoint(Vector2 local)
        {
            var abs = local + GUIClip.Offset;
            var m = GUI.matrix;
            if (!m.isIdentity)
                abs = (Vector2)m.MultiplyPoint3x4(new Vector3(abs.x, abs.y, 0f));
            return new Vector2(SanitizeFloat(abs.x), SanitizeFloat(abs.y));
        }

        static void MarkHasPositioned()
        {
            if (s_Current != null) s_Current.HasPositionedCommands = true;
        }

        internal static void RecordPositionedLabel(Rect position, GUIContent content, GUIStyle style)
        {
            if (content == null) return;
            string text = content.text ?? "";
            string tooltip = content.tooltip ?? "";
            var r = UnclipRect(position);
            if (r.width <= 0.5f && r.height <= 0.5f) return;

            if (content.image != null)
            {
                var tex = PublishIcon(content.image);
                if (tex != null)
                {
                    MarkHasPositioned();
                    if (string.IsNullOrEmpty(text))
                    {
                        Emit(new GuiStreamCommand
                        {
                            Id = NextId(),
                            Kind = "texture",
                            Tooltip = tooltip,
                            Rect = r,
                            Texture = tex,
                            Enabled = GUI.enabled,
                            Indent = EditorGUI.indentLevel,
                        });
                        return;
                    }
                    float iconSz = Math.Clamp(r.height - 2f, 12f, 16f);
                    var iconRect = new Rect(r.x, r.y + MathF.Max(0f, (r.height - iconSz) * 0.5f), iconSz, iconSz);
                    Emit(new GuiStreamCommand
                    {
                        Id = NextId(),
                        Kind = "texture",
                        Tooltip = tooltip,
                        Rect = iconRect,
                        Texture = tex,
                        Enabled = GUI.enabled,
                        Indent = EditorGUI.indentLevel,
                    });
                    float shift = iconSz + 4f;
                    r = new Rect(r.x + shift, r.y, MathF.Max(16f, r.width - shift), r.height);
                }
                else if (string.IsNullOrEmpty(text))
                {
                    return;
                }
            }
            if (string.IsNullOrEmpty(text)) return;

            MarkHasPositioned();
            Color? col = null;
            var tint = GUI.color * GUI.contentColor;
            if (tint != Color.white && tint.a > 0.01f)
                col = tint;
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "label",
                Text = text,
                Tooltip = tooltip,
                Rect = r,
                Color = col,
                Enabled = GUI.enabled,
                Bold = IsBoldStyle(style),
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordBox(Rect position, GUIContent content, GUIStyle style)
        {
            var r = UnclipRect(position);
            if (r.width <= 0.5f || r.height <= 0.5f) return;
            MarkHasPositioned();
            var bg = GUI.backgroundColor * GUI.color;
            // Subtle dark editor box surface tinted by GUI.backgroundColor.
            var fill = new Color(0.16f * bg.r, 0.17f * bg.g, 0.19f * bg.b, Mathf.Clamp01(0.85f * bg.a));
            var stroke = new Color(0.28f, 0.30f, 0.34f, Mathf.Clamp01(0.75f * bg.a));
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "box",
                Text = content?.text ?? "",
                Tooltip = content?.tooltip ?? "",
                Rect = r,
                Texture = PublishIcon(content?.image),
                Color = fill,
                StrokeColor = stroke,
                Thickness = 1f,
                Enabled = GUI.enabled,
                Bold = IsBoldStyle(style),
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static bool RecordPositionedButton(Rect position, GUIContent content)
        {
            string id = NextId();
            var r = UnclipRect(position);
            string text = LabelText(content);
            string tooltip = LabelTooltip(content);
            var icon = PublishIcon(content?.image);
            if (r.width > 0.5f && r.height > 0.5f)
            {
                MarkHasPositioned();
                Emit(new GuiStreamCommand
                {
                    Id = id,
                    Kind = "button",
                    Label = text,
                    Text = text,
                    Tooltip = tooltip,
                    Rect = r,
                    Texture = icon,
                    Enabled = GUI.enabled,
                    Indent = EditorGUI.indentLevel,
                });
            }
            if (GUI.enabled && TryConsumeEvent(id, out var ev)
                && (string.Equals(ev.Kind, "click", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ev.Kind, "change", StringComparison.OrdinalIgnoreCase)))
            {
                MarkChanged();
                return true;
            }
            return false;
        }

        internal static bool RecordPositionedToggle(Rect position, GUIContent content, bool value)
        {
            string id = NextId();
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadBool(ev.Value, out bool next))
            {
                value = next;
                MarkChanged();
            }
            var r = UnclipRect(position);
            string text = LabelText(content);
            string tooltip = LabelTooltip(content);
            var icon = PublishIcon(content?.image);
            if (r.width > 0.5f && r.height > 0.5f)
            {
                MarkHasPositioned();
                Emit(new GuiStreamCommand
                {
                    Id = id,
                    Kind = "toggle",
                    Label = "",
                    Text = text,
                    Tooltip = tooltip,
                    Value = JsonValue.Create(value),
                    Rect = r,
                    Texture = icon,
                    Enabled = GUI.enabled,
                    Indent = EditorGUI.indentLevel,
                });
            }
            return value;
        }

        internal static bool RecordDropdownButton(Rect position, GUIContent content, bool isLayout = false)
        {
            string id = NextId();
            string text = LabelText(content);
            string tooltip = LabelTooltip(content);
            var icon = PublishIcon(content?.image);
            Rect? rect = null;
            if (!isLayout && position.width > 0.5f && position.height > 0.5f)
            {
                rect = UnclipRect(position);
                MarkHasPositioned();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "dropdown_button",
                Label = text,
                Text = text,
                Tooltip = tooltip,
                Rect = rect,
                Texture = icon,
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

        internal static int RecordToolbar(int selected, GUIContent[] contents)
        {
            string id = NextId();
            int count = contents?.Length ?? 0;
            var opts = new string[count];
            for (int i = 0; i < count; i++)
            {
                var c = contents[i];
                string t = c?.text ?? "";
                if (string.IsNullOrEmpty(t)) t = c?.tooltip ?? "";
                if (string.IsNullOrEmpty(t)) t = $"Tab {i + 1}";
                opts[i] = t;
            }
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadInt(ev.Value, out int next))
            {
                if (next >= 0 && next < count)
                {
                    selected = next;
                    MarkChanged();
                }
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "toolbar",
                Value = JsonValue.Create(selected),
                Options = opts,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return selected;
        }

        internal static string RecordSearchField(string value, string placeholder = "Search...")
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
                Kind = "search_field",
                Label = placeholder ?? "Search...",
                Value = JsonValue.Create(value ?? ""),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value ?? "";
        }

        internal static void RecordDrawTexture(Rect position, Texture image, Rect uvRect, Color tint, byte channelMask, float mipLevel)
        {
            var r = UnclipRect(position);
            if (r.width <= 0.5f || r.height <= 0.5f) return;
            var tex = PublishTexture(image, uvRect, tint, channelMask, mipLevel);
            if (tex == null) return;
            MarkHasPositioned();
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "texture",
                Rect = r,
                Texture = tex,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordRectFill(Rect position, Color fill, Color outline, float thickness, string text)
        {
            var r = UnclipRect(position);
            if (r.width <= 0.5f || r.height <= 0.5f) return;
            if (fill.a <= 0.001f && outline.a <= 0.001f && string.IsNullOrEmpty(text)) return;
            MarkHasPositioned();
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "rect_fill",
                Text = text ?? "",
                Rect = r,
                Color = fill,
                StrokeColor = outline.a > 0.001f ? outline : (Color?)null,
                Thickness = SanitizeFloat(MathF.Max(0f, thickness)),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordLines(float[] xyPoints, Color color, float thickness, bool isStrip)
        {
            if (xyPoints == null || xyPoints.Length < 4 || color.a <= 0.001f) return;
            int pairCount = Math.Min(xyPoints.Length / 2, 16384);
            var pts = new float[pairCount * 2];
            for (int i = 0; i < pairCount; i++)
            {
                var p = UnclipPoint(new Vector2(xyPoints[i * 2], xyPoints[i * 2 + 1]));
                pts[i * 2] = p.x;
                pts[i * 2 + 1] = p.y;
            }
            MarkHasPositioned();
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = isStrip ? "polyline" : "lines",
                Color = color,
                Thickness = SanitizeFloat(Math.Clamp(thickness > 0f ? thickness : 1f, 0.5f, 8f)),
                Points = pts,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordBeginClip(Rect absRect)
        {
            var r = GUIClip.ToScreen(absRect);
            var sanitized = new Rect(
                SanitizeFloat(r.x),
                SanitizeFloat(r.y),
                SanitizeFloat(MathF.Max(0f, r.width)),
                SanitizeFloat(MathF.Max(0f, r.height)));
            MarkHasPositioned();
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "clip_begin",
                Rect = sanitized,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordEndClip()
        {
            MarkHasPositioned();
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "clip_end",
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        static bool IsCanvasCommand(GuiStreamCommand c)
        {
            if (c == null) return false;
            switch (c.Kind)
            {
                case "rect_fill":
                case "box":
                case "lines":
                case "polyline":
                case "clip_begin":
                case "clip_end":
                case "mesh":
                    return true;
                case "canvas_begin":
                case "canvas_end":
                case "imgui_substream_begin":
                case "imgui_substream_end":
                    return false;
                default:
                    return c.Rect.HasValue;
            }
        }

        static bool IsValidLayoutRect(Rect? r) =>
            r.HasValue
            && float.IsFinite(r.Value.x)
            && float.IsFinite(r.Value.y)
            && float.IsFinite(r.Value.width)
            && float.IsFinite(r.Value.height)
            && r.Value.width > 0.5f
            && r.Value.height > 0.5f;

        static bool RectsOverlapOrTouch(Rect a, Rect b, float pad = 4f) =>
            a.xMin <= b.xMax + pad
            && a.xMax >= b.xMin - pad
            && a.yMin <= b.yMax + pad
            && a.yMax >= b.yMin - pad;

        static bool IsPromotableContainerBegin(string kind, out string closeKind)
        {
            switch (kind)
            {
                case "horizontal_begin": closeKind = "horizontal_end"; return true;
                case "toolbar_begin": closeKind = "toolbar_end"; return true;
                case "vertical_begin": closeKind = "vertical_end"; return true;
                case "box_begin": closeKind = "box_end"; return true;
                default: closeKind = null; return false;
            }
        }

        static bool IsCanvasRenderableLeaf(string kind) => kind switch
        {
            "label" or "button" or "toolbar_button" or "dropdown_button"
            or "toggle" or "toolbar_toggle" or "foldout"
            or "text" or "text_area" or "search_field"
            or "float" or "double" or "int" or "long"
            or "slider" or "int_slider" or "color"
            or "popup" or "enum_popup" or "mask"
            or "object_field" or "curve" or "gradient"
            or "progress_bar" or "help_box" or "min_max_slider"
            or "vector2" or "vector3" or "vector4"
            or "texture" or "rect_fill" or "box"
            or "lines" or "polyline" or "mesh" => true,
            _ => false,
        };

        static int FindMatchingContainerEnd(List<GuiStreamCommand> raw, int openIdx, string openKind, string closeKind)
        {
            int depth = 1;
            for (int k = openIdx + 1; k < raw.Count; k++)
            {
                string kind = raw[k]?.Kind;
                if (kind == openKind) depth++;
                else if (kind == closeKind)
                {
                    depth--;
                    if (depth == 0) return k;
                }
            }
            return -1;
        }

        static bool TryPromoteMixedContainer(
            List<GuiStreamCommand> raw,
            int openIdx,
            int closeIdx,
            List<GuiStreamCommand> dest)
        {
            if (!IsValidLayoutRect(raw[openIdx].LayoutRect))
                return false;
            var containerRect = raw[openIdx].LayoutRect.Value;

            bool hasDirectPositionedOverlap = false;
            bool hasFlowLeaf = false;
            bool hasNestedContainerWithDrawables = false;
            int nestedContainerDepth = 0;

            for (int k = openIdx + 1; k < closeIdx; k++)
            {
                var c = raw[k];
                if (c == null) continue;
                string kind = c.Kind;
                if (kind == "scroll_begin" || kind == "split_begin" || kind == "popup_card_begin"
                    || kind == "canvas_begin" || kind == "imgui_substream_begin")
                    return false;

                if (kind == "horizontal_begin" || kind == "toolbar_begin"
                    || kind == "vertical_begin" || kind == "box_begin")
                {
                    nestedContainerDepth++;
                    continue;
                }
                if (kind == "horizontal_end" || kind == "toolbar_end"
                    || kind == "vertical_end" || kind == "box_end")
                {
                    if (nestedContainerDepth > 0) nestedContainerDepth--;
                    continue;
                }
                if (kind == "disabled_begin" || kind == "disabled_end"
                    || kind == "space" || kind == "separator"
                    || kind == "clip_begin" || kind == "clip_end")
                    continue;

                if (kind == "foldout_begin")
                {
                    // Single-line EditorGUILayout.Foldout emits an adjacent foldout_begin + foldout_end pair.
                    if (k + 1 >= closeIdx || raw[k + 1]?.Kind != "foldout_end")
                        return false;
                    if (!IsValidLayoutRect(c.LayoutRect))
                        return false;
                    hasFlowLeaf = true;
                    if (nestedContainerDepth > 0)
                        hasNestedContainerWithDrawables = true;
                    k++;
                    continue;
                }

                if (c.Rect.HasValue)
                {
                    if (nestedContainerDepth == 0 && RectsOverlapOrTouch(containerRect, c.Rect.Value))
                        hasDirectPositionedOverlap = true;
                    else if (nestedContainerDepth > 0)
                        hasNestedContainerWithDrawables = true;
                    continue;
                }

                if (!IsCanvasRenderableLeaf(kind) || !IsValidLayoutRect(c.LayoutRect))
                    return false;
                hasFlowLeaf = true;
                if (nestedContainerDepth > 0)
                    hasNestedContainerWithDrawables = true;
            }

            if (!hasDirectPositionedOverlap || (!hasFlowLeaf && !hasNestedContainerWithDrawables))
                return false;

            if (raw[openIdx].Kind == "box_begin")
            {
                dest.Add(new GuiStreamCommand
                {
                    Id = $"{raw[openIdx].Id}_bg",
                    Kind = "box",
                    Rect = containerRect,
                    FromMixedLayoutPromotion = true,
                    Enabled = raw[openIdx].Enabled,
                    Indent = raw[openIdx].Indent,
                });
            }

            for (int k = openIdx + 1; k < closeIdx; k++)
            {
                var c = raw[k];
                if (c == null) continue;
                string kind = c.Kind;
                if (kind == "horizontal_begin" || kind == "horizontal_end"
                    || kind == "toolbar_begin" || kind == "toolbar_end"
                    || kind == "vertical_begin" || kind == "vertical_end"
                    || kind == "box_end" || kind == "disabled_begin" || kind == "disabled_end"
                    || kind == "space" || kind == "separator")
                    continue;

                if (kind == "box_begin")
                {
                    if (IsValidLayoutRect(c.LayoutRect))
                    {
                        dest.Add(new GuiStreamCommand
                        {
                            Id = $"{c.Id}_bg",
                            Kind = "box",
                            Rect = c.LayoutRect.Value,
                            FromMixedLayoutPromotion = true,
                            Enabled = c.Enabled,
                            Indent = c.Indent,
                        });
                    }
                    continue;
                }

                if (kind == "foldout_begin" && k + 1 < closeIdx && raw[k + 1]?.Kind == "foldout_end")
                {
                    c.Kind = "foldout";
                    c.Rect = c.LayoutRect;
                    c.FromMixedLayoutPromotion = true;
                    dest.Add(c);
                    k++;
                    continue;
                }

                if (c.Rect.HasValue || kind == "clip_begin" || kind == "clip_end")
                {
                    c.FromMixedLayoutPromotion = true;
                    dest.Add(c);
                    continue;
                }

                c.Rect = c.LayoutRect;
                c.FromMixedLayoutPromotion = true;
                dest.Add(c);
            }

            return true;
        }

        /// <summary>Promotes IMGUI layout containers that mix flow controls (labels, foldouts,
        /// fields) or nested promotable containers with overlapping explicit-rect draws (buttons,
        /// icons, borders, backgrounds) into a single unified coordinate space using the real
        /// Layout-pass rects.</summary>
        static List<GuiStreamCommand> PromoteMixedLayoutContainers(List<GuiStreamCommand> raw)
        {
            if (raw == null || raw.Count == 0) return raw;
            var promoted = new List<GuiStreamCommand>(raw.Count);
            int i = 0;
            while (i < raw.Count)
            {
                var c = raw[i];
                if (c != null && IsPromotableContainerBegin(c.Kind, out string closeKind))
                {
                    int closeIdx = FindMatchingContainerEnd(raw, i, c.Kind, closeKind);
                    if (closeIdx > i && TryPromoteMixedContainer(raw, i, closeIdx, promoted))
                    {
                        i = closeIdx + 1;
                        continue;
                    }
                }
                promoted.Add(c);
                i++;
            }
            return promoted;
        }

        static List<GuiStreamCommand> WrapPositionedRunsInCanvases(List<GuiStreamCommand> raw)
        {
            if (raw == null || raw.Count == 0) return raw;
            raw = PromoteMixedLayoutContainers(raw);
            var output = new List<GuiStreamCommand>(raw.Count + 8);
            int i = 0;
            while (i < raw.Count)
            {
                if (!IsCanvasCommand(raw[i]))
                {
                    output.Add(raw[i]);
                    i++;
                    continue;
                }

                int runStart = i;
                while (i < raw.Count && IsCanvasCommand(raw[i]))
                    i++;
                int runEnd = i;

                // Measure visible primitives (exclude lone clip markers with no drawables,
                // and clamp primitives drawn inside an active clip rect so out-of-bounds
                // background grids cannot blow up the canvas bounding box).
                float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
                int visibleCount = 0;
                bool fromMixedPromotion = false;
                var clipBounds = new Stack<Rect>();
                for (int k = runStart; k < runEnd; k++)
                {
                    var c = raw[k];
                    if (c.FromMixedLayoutPromotion) fromMixedPromotion = true;
                    if (c.Kind == "clip_begin")
                    {
                        if (c.Rect.HasValue && c.Rect.Value.width > 0f && c.Rect.Value.height > 0f
                            && c.Rect.Value.width < 8192f && c.Rect.Value.height < 8192f)
                        {
                            var cr = c.Rect.Value;
                            if (clipBounds.Count > 0)
                            {
                                var p = clipBounds.Peek();
                                float ix0 = MathF.Max(p.xMin, cr.xMin);
                                float iy0 = MathF.Max(p.yMin, cr.yMin);
                                float ix1 = MathF.Min(p.xMax, cr.xMax);
                                float iy1 = MathF.Min(p.yMax, cr.yMax);
                                cr = new Rect(ix0, iy0, MathF.Max(0f, ix1 - ix0), MathF.Max(0f, iy1 - iy0));
                            }
                            clipBounds.Push(cr);
                        }
                        else if (clipBounds.Count > 0)
                        {
                            clipBounds.Push(clipBounds.Peek());
                        }
                        continue;
                    }
                    if (c.Kind == "clip_end")
                    {
                        if (clipBounds.Count > 0) clipBounds.Pop();
                        continue;
                    }
                    visibleCount++;
                    if (c.Rect.HasValue)
                    {
                        var r = c.Rect.Value;
                        if (r.width > 0f && r.height > 0f && MathF.Abs(r.x) < 16000f && MathF.Abs(r.y) < 16000f)
                        {
                            float rx0 = r.xMin;
                            float ry0 = r.yMin;
                            float rx1 = MathF.Min(r.xMax, r.xMin + 4096f);
                            float ry1 = MathF.Min(r.yMax, r.yMin + 2048f);
                            if (clipBounds.Count > 0)
                            {
                                var cb = clipBounds.Peek();
                                if (cb.width > 0f && cb.height > 0f)
                                {
                                    rx0 = MathF.Max(rx0, cb.xMin);
                                    ry0 = MathF.Max(ry0, cb.yMin);
                                    rx1 = MathF.Min(rx1, cb.xMax);
                                    ry1 = MathF.Min(ry1, cb.yMax);
                                }
                            }
                            if (rx1 > rx0 && ry1 > ry0)
                            {
                                if (rx0 < minX) minX = rx0;
                                if (ry0 < minY) minY = ry0;
                                if (rx1 > maxX) maxX = rx1;
                                if (ry1 > maxY) maxY = ry1;
                            }
                        }
                    }
                    if (c.Points != null && (c.Kind == "lines" || c.Kind == "polyline"))
                    {
                        bool hasClip = clipBounds.Count > 0 && clipBounds.Peek().width > 0f && clipBounds.Peek().height > 0f;
                        Rect cb = hasClip ? clipBounds.Peek() : default;
                        for (int p = 0; p + 1 < c.Points.Length; p += 2)
                        {
                            float px = c.Points[p], py = c.Points[p + 1];
                            if (MathF.Abs(px) < 16000f && MathF.Abs(py) < 16000f)
                            {
                                if (hasClip)
                                {
                                    px = Math.Clamp(px, cb.xMin, cb.xMax);
                                    py = Math.Clamp(py, cb.yMin, cb.yMax);
                                }
                                if (px < minX) minX = px;
                                if (py < minY) minY = py;
                                if (px > maxX) maxX = px;
                                if (py > maxY) maxY = py;
                            }
                        }
                    }
                }

                if (visibleCount == 0)
                    continue;

                if (!float.IsFinite(minX) || !float.IsFinite(minY))
                {
                    minX = 0f;
                    minY = 0f;
                    maxX = 640f;
                    maxY = 360f;
                }

                float minCanvasW = fromMixedPromotion ? 16f : 64f;
                float minCanvasH = fromMixedPromotion ? 16f : 24f;
                float canvasW = MathF.Max(minCanvasW, MathF.Min(4096f, maxX - minX));
                float canvasH = MathF.Max(minCanvasH, MathF.Min(2048f, maxY - minY));

                output.Add(new GuiStreamCommand
                {
                    Id = $"canvas_{runStart}",
                    Kind = "canvas_begin",
                    Rect = new Rect(0f, 0f, canvasW, canvasH),
                    Color = fromMixedPromotion ? Color.clear : (Color?)null,
                    Enabled = true,
                });

                int clipDepth = 0;
                for (int k = runStart; k < runEnd; k++)
                {
                    var c = raw[k];
                    if (c.Kind == "clip_begin")
                    {
                        clipDepth++;
                    }
                    else if (c.Kind == "clip_end")
                    {
                        if (clipDepth == 0) continue;
                        clipDepth--;
                    }
                    if (c.Rect.HasValue)
                    {
                        var r = c.Rect.Value;
                        c.Rect = new Rect(r.x - minX, r.y - minY, r.width, r.height);
                    }
                    if (c.Points != null && (c.Kind == "lines" || c.Kind == "polyline"))
                    {
                        for (int p = 0; p + 1 < c.Points.Length; p += 2)
                        {
                            c.Points[p] -= minX;
                            c.Points[p + 1] -= minY;
                        }
                    }
                    output.Add(c);
                }
                while (clipDepth-- > 0)
                {
                    output.Add(new GuiStreamCommand
                    {
                        Id = $"clip_auto_end_{runStart}_{clipDepth}",
                        Kind = "clip_end",
                        Enabled = true,
                    });
                }

                output.Add(new GuiStreamCommand
                {
                    Id = $"canvas_end_{runStart}",
                    Kind = "canvas_end",
                    Enabled = true,
                });
            }
            return output;
        }

        internal static void RecordBeginDisabled(bool disabled)
        {
            if (s_Current != null && s_Current.ExplicitRectDepth > 0) return;
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "disabled_begin",
                Value = JsonValue.Create(disabled),
                Enabled = !disabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordEndDisabled()
        {
            if (s_Current != null && s_Current.ExplicitRectDepth > 0) return;
            EmitLayoutMarker("disabled_end");
        }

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
            RecordButton(LabelText(content), LabelTooltip(content), PublishIcon(content?.image));

        internal static bool RecordButton(string text, string tooltip = "", GuiStreamTexture icon = null)
        {
            string id = NextId();
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "button",
                Label = text ?? "",
                Text = text ?? "",
                Tooltip = tooltip ?? "",
                Texture = icon,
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

        internal static bool RecordToggle(GUIContent label, bool value, Rect? position = null)
        {
            var icon = PublishIcon(label?.image);
            string text = LabelText(label);
            string tip = LabelTooltip(label);
            var rect = ResolveExplicitRect(position);
            if (icon != null || rect.HasValue)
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
                    Label = (rect.HasValue && icon == null) ? text : "",
                    Text = icon != null ? text : "",
                    Tooltip = tip,
                    Rect = rect,
                    Texture = icon,
                    Value = JsonValue.Create(value),
                    Enabled = GUI.enabled,
                    Indent = EditorGUI.indentLevel,
                });
                return value;
            }
            return RecordToggle(text, value, tip);
        }

        internal static bool RecordToggleLeft(GUIContent label, bool value, Rect? position = null)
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
                Label = "",
                Text = LabelText(label),
                Tooltip = LabelTooltip(label),
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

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

        internal static int RecordInt(GUIContent label, int value, Rect? position = null) =>
            RecordInt(LabelText(label), value, LabelTooltip(label), position);

        internal static int RecordInt(string label, int value, string tooltip = "", Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static long RecordLong(GUIContent label, long value, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static float RecordFloat(GUIContent label, float value, Rect? position = null) =>
            RecordFloat(LabelText(label), value, LabelTooltip(label), position);

        internal static float RecordFloat(string label, float value, string tooltip = "", Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(SanitizeFloat(value)),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static double RecordDouble(GUIContent label, double value, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(SanitizeDouble(value)),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static float RecordSlider(GUIContent label, float value, float leftValue, float rightValue, Rect? position = null) =>
            RecordSlider(LabelText(label), value, leftValue, rightValue, LabelTooltip(label), position);

        internal static float RecordSlider(string label, float value, float leftValue, float rightValue, string tooltip = "", Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(SanitizeFloat(value)),
                Min = SanitizeDouble(lo),
                Max = SanitizeDouble(hi),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static int RecordIntSlider(GUIContent label, int value, int leftValue, int rightValue, Rect? position = null) =>
            RecordIntSlider(LabelText(label), value, leftValue, rightValue, LabelTooltip(label), position);

        internal static int RecordIntSlider(string label, int value, int leftValue, int rightValue, string tooltip = "", Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(value),
                Min = lo,
                Max = hi,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static void RecordMinMaxSlider(GUIContent label, ref float minValue, ref float maxValue, float minLimit, float maxLimit, Rect? position = null)
        {
            string id = NextId();
            float lo = Mathf.Min(minLimit, maxLimit);
            float hi = Mathf.Max(minLimit, maxLimit);
            if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadVector2(ev.Value, out var next))
            {
                float nMin = Mathf.Clamp(next.x, lo, hi);
                float nMax = Mathf.Clamp(Mathf.Max(nMin, next.y), lo, hi);
                minValue = nMin;
                maxValue = nMax;
                MarkChanged();
            }
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "min_max_slider",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Rect = ResolveExplicitRect(position),
                Value = new JsonObject
                {
                    ["x"] = SanitizeFloat(minValue),
                    ["y"] = SanitizeFloat(maxValue),
                },
                Min = SanitizeDouble(lo),
                Max = SanitizeDouble(hi),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static string RecordText(GUIContent label, string value, bool multiline = false, Rect? position = null) =>
            RecordText(LabelText(label), value, multiline, LabelTooltip(label), position);

        internal static string RecordText(string label, string value, bool multiline = false, string tooltip = "", Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(value ?? ""),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value ?? "";
        }

        internal static Vector2 RecordVector2(GUIContent label, Vector2 value, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = new JsonObject { ["x"] = SanitizeFloat(value.x), ["y"] = SanitizeFloat(value.y) },
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return value;
        }

        internal static Vector3 RecordVector3(GUIContent label, Vector3 value, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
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

        internal static Vector4 RecordVector4(GUIContent label, Vector4 value, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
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

        internal static Color RecordColor(GUIContent label, Color value, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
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

        internal static void RecordCurve(GUIContent label, AnimationCurve curve, Color color, Rect? position = null)
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "curve",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Rect = ResolveExplicitRect(position),
                Color = color.a > 0.01f ? color : new Color(0.35f, 0.88f, 0.48f, 1f),
                Points = EditorUitkHost.SampleCurvePoints(curve),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static void RecordGradient(GUIContent label, Gradient gradient, Rect? position = null)
        {
            Emit(new GuiStreamCommand
            {
                Id = NextId(),
                Kind = "gradient",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Rect = ResolveExplicitRect(position),
                Value = EditorUitkHost.SampleGradientStops(gradient),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
        }

        internal static int RecordPopup(GUIContent label, int selectedIndex, string[] options, bool isEnum = false, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(selectedIndex),
                Options = options,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return selectedIndex;
        }

        internal static int RecordPopup(GUIContent label, int selectedIndex, GUIContent[] options, bool isEnum = false, Rect? position = null)
        {
            var names = new string[options?.Length ?? 0];
            for (int i = 0; i < names.Length; i++)
                names[i] = options[i]?.text ?? "";
            return RecordPopup(label, selectedIndex, names, isEnum, position);
        }

        internal static int RecordMask(GUIContent label, int mask, string[] options, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = JsonValue.Create(mask),
                Options = options,
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return mask;
        }

        internal static Object RecordObjectField(GUIContent label, Object obj, Type objType, Rect? position = null)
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
                Rect = ResolveExplicitRect(position),
                Value = valObj,
                ObjectType = objType?.Name ?? "Object",
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            return obj;
        }

        internal static bool RecordFoldout(GUIContent label, bool foldout, bool isHeaderGroup, Rect? position = null)
        {
            string id = NextId();
            if (TryConsumeEvent(id, out var ev) && TryReadBool(ev.Value, out bool next))
            {
                foldout = next;
                MarkChanged();
            }
            var rect = ResolveExplicitRect(position);
            Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = rect.HasValue && !isHeaderGroup ? "foldout" : "foldout_begin",
                Label = LabelText(label),
                Tooltip = LabelTooltip(label),
                Rect = rect,
                Value = JsonValue.Create(foldout),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
            if (!isHeaderGroup && !rect.HasValue)
                EmitLayoutMarker("foldout_end");
            return foldout;
        }

        internal static bool RecordInspectorTitlebar(bool foldout, Object[] targetObjs, bool expandable)
        {
            string title = "";
            if (targetObjs != null && targetObjs.Length > 0 && targetObjs[0] != null)
            {
                var t = targetObjs[0];
                string typeName = ObjectNames.NicifyVariableName(t.GetType().Name);
                title = !string.IsNullOrEmpty(t.name) && !string.Equals(t.name, t.GetType().Name, StringComparison.OrdinalIgnoreCase)
                    ? $"{t.name} ({typeName})"
                    : typeName;
            }
            if (!expandable)
            {
                RecordHeader(title);
                return true;
            }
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
                Label = title,
                Bold = true,
                Value = JsonValue.Create(foldout),
                Enabled = GUI.enabled,
                Indent = EditorGUI.indentLevel,
            });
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
            }, out changed, runLayoutPass: false);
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
                    case UnityEditor.UIElements.Toolbar toolbar:
                    {
                        RecordBeginToolbar();
                        for (int i = 0; i < toolbar.childCount; i++)
                            WalkVisualElement(toolbar[i], serializedObject);
                        RecordEndToolbar();
                        return;
                    }
                    case EditorToolbarButton etBtn:
                    {
                        string id = NextId();
                        Emit(new GuiStreamCommand
                        {
                            Id = id,
                            Kind = "toolbar_button",
                            Label = etBtn.text ?? "",
                            Text = etBtn.text ?? "",
                            Tooltip = etBtn.tooltip ?? "",
                            Texture = PublishIcon(etBtn.icon),
                            Enabled = GUI.enabled,
                            Indent = EditorGUI.indentLevel,
                        });
                        if (GUI.enabled && TryConsumeEvent(id, out var ev)
                            && (string.Equals(ev.Kind, "click", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(ev.Kind, "change", StringComparison.OrdinalIgnoreCase)))
                        {
                            etBtn.clickable?.SimulateSingleClick(null);
                            MarkChanged();
                        }
                        return;
                    }
                    case ToolbarButton tBtn:
                    {
                        string id = NextId();
                        Emit(new GuiStreamCommand
                        {
                            Id = id,
                            Kind = "toolbar_button",
                            Label = tBtn.text ?? "",
                            Text = tBtn.text ?? "",
                            Tooltip = tBtn.tooltip ?? "",
                            Enabled = GUI.enabled,
                            Indent = EditorGUI.indentLevel,
                        });
                        if (GUI.enabled && TryConsumeEvent(id, out var ev)
                            && (string.Equals(ev.Kind, "click", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(ev.Kind, "change", StringComparison.OrdinalIgnoreCase)))
                        {
                            tBtn.clickable?.SimulateSingleClick(null);
                            MarkChanged();
                        }
                        return;
                    }
                    case EditorToolbarToggle etTog:
                    {
                        string id = NextId();
                        bool cur = etTog.value;
                        if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadBool(ev.Value, out bool next))
                        {
                            etTog.value = next;
                            cur = etTog.value;
                            MarkChanged();
                        }
                        Emit(new GuiStreamCommand
                        {
                            Id = id,
                            Kind = "toolbar_toggle",
                            Label = "",
                            Text = !string.IsNullOrEmpty(etTog.text) ? etTog.text : (etTog.textIcon ?? ""),
                            Tooltip = etTog.tooltip ?? "",
                            Texture = PublishIcon(cur ? (etTog.onIcon ?? etTog.offIcon) : (etTog.offIcon ?? etTog.onIcon)),
                            Value = JsonValue.Create(cur),
                            Enabled = GUI.enabled,
                            Indent = EditorGUI.indentLevel,
                        });
                        return;
                    }
                    case ToolbarToggle tTog:
                    {
                        string id = NextId();
                        bool cur = tTog.value;
                        if (GUI.enabled && TryConsumeEvent(id, out var ev) && TryReadBool(ev.Value, out bool next))
                        {
                            tTog.value = next;
                            cur = tTog.value;
                            MarkChanged();
                        }
                        Emit(new GuiStreamCommand
                        {
                            Id = id,
                            Kind = "toolbar_toggle",
                            Label = "",
                            Text = !string.IsNullOrEmpty(tTog.text) ? tTog.text : (tTog.label ?? ""),
                            Tooltip = tTog.tooltip ?? "",
                            Value = JsonValue.Create(cur),
                            Enabled = GUI.enabled,
                            Indent = EditorGUI.indentLevel,
                        });
                        return;
                    }
                    case ToolbarMenu tMenu:
                    {
                        RecordDropdownButton(default, new GUIContent(tMenu.text ?? "", tMenu.tooltip ?? ""), isLayout: true);
                        return;
                    }
                    case ToolbarSearchField tSearch:
                    {
                        string next = RecordSearchField(tSearch.value ?? "", "Search...");
                        if (!string.Equals(next, tSearch.value, StringComparison.Ordinal))
                        {
                            tSearch.value = next;
                            MarkChanged();
                        }
                        return;
                    }
                    case TwoPaneSplitView split:
                    {
                        Emit(new GuiStreamCommand
                        {
                            Id = NextId(),
                            Kind = "split_begin",
                            Value = JsonValue.Create(split.orientation == TwoPaneSplitViewOrientation.Vertical),
                            Enabled = GUI.enabled,
                            Indent = EditorGUI.indentLevel,
                        });
                        for (int i = 0; i < split.childCount; i++)
                        {
                            if (i > 0) EmitLayoutMarker("split_pane");
                            WalkVisualElement(split[i], serializedObject);
                        }
                        EmitLayoutMarker("split_end");
                        return;
                    }
                    case Image img:
                    {
                        Texture texObj = img.image ?? (img.sprite != null ? img.sprite.texture : null);
                        if (texObj != null)
                        {
                            var tex = PublishTexture(texObj, new Rect(0f, 0f, 1f, 1f), img.tintColor, channelMask: 6, mipLevel: 0f);
                            if (tex != null)
                            {
                                Emit(new GuiStreamCommand
                                {
                                    Id = NextId(),
                                    Kind = "texture",
                                    Tooltip = img.tooltip ?? "",
                                    Texture = tex,
                                    Enabled = GUI.enabled,
                                    Indent = EditorGUI.indentLevel,
                                });
                            }
                        }
                        return;
                    }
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
                        var l = imgui.layout;
                        if (!float.IsFinite(l.width) || !float.IsFinite(l.height) || l.width <= 1f || l.height <= 1f)
                        {
                            float fw = s_CurrentWindowWidth >= 64f ? s_CurrentWindowWidth : 800f;
                            float fh = s_CurrentWindowHeight >= 64f ? MathF.Max(240f, s_CurrentWindowHeight - 40f) : 480f;
                            imgui.layout = new Rect(0f, 0f, fw, fh);
                        }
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
                        bool isRow = el is UnityEditor.Overlays.OverlayToolbar
                            || (el.style.flexDirection.keyword == StyleKeyword.Undefined
                                && el.style.flexDirection.value == FlexDirection.Row);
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

        internal static bool TryReadBool(JsonNode node, out bool result)
        {
            result = false;
            if (node is JsonValue v && v.TryGetValue<bool>(out result)) return true;
            return false;
        }

        internal static bool TryReadInt(JsonNode node, out int result)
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

        internal static bool TryReadLong(JsonNode node, out long result)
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

        internal static bool TryReadFloat(JsonNode node, out float result)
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

        internal static bool TryReadDouble(JsonNode node, out double result)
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

        internal static bool TryReadString(JsonNode node, out string result)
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

        internal static bool TryReadColor(JsonNode node, out Color result)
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
