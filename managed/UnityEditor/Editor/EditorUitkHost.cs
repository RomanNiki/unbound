using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Unbound.Runtime;
using Unbound.UIElements;
using UnityEditor;
using UnityEditor.Toolbars;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace Unbound.Editor
{
    /// <summary>
    /// Native layout-driven Editor UI Toolkit (<c>CreateGUI</c> / <c>rootVisualElement</c>) host:
    /// dispatches binary pointer, wheel, keyboard, focus, drag, and context-menu events into an
    /// Editor <see cref="Panel"/>, ticks scheduled items / data bindings / animations / Yoga layout,
    /// and emits positioned visual boxes, rounded corners, per-side borders, GPU texture blits,
    /// <see cref="Painter2D"/> / <see cref="MeshGenerationContext"/> triangulated vector meshes,
    /// styled typography, interactive controls, and nested <see cref="IMGUIContainer"/> streams
    /// over the binary <see cref="EditorGuiStream"/> protocol (zero JSON strings).
    /// </summary>
    internal static class EditorUitkHost
    {
        [ThreadStatic] static List<Vector2> s_MeshPositions;
        [ThreadStatic] static List<Color32> s_MeshColors;
        [ThreadStatic] static List<int> s_MeshIndices;

        static readonly ConditionalWeakTable<Panel, PanelInteractionState> s_PanelStates = new();

        sealed class PanelInteractionState
        {
            internal Vector2 LastPointerPos;
        }

        static PanelInteractionState StateFor(Panel panel) => s_PanelStates.GetOrCreateValue(panel);

        // ── 1. Real UI Toolkit IPanel Input Event Dispatch (zero JSON) ───────────────────────────

        internal static bool DispatchPanelEvents(
            Panel panel,
            VisualElement root,
            IReadOnlyList<GuiStreamEvent> events)
        {
            if (panel == null || panel.disposed || root == null || events == null || events.Count == 0)
                return false;

            bool dispatchedAny = false;
            var state = StateFor(panel);

            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev == null || !string.Equals(ev.ControlId, "__uitk__", StringComparison.Ordinal))
                    continue;
                var obj = ev.Value as JsonObject;
                if (obj == null) continue;

                dispatchedAny = true;
                try
                {
                    switch (ev.Kind)
                    {
                        case "pointer_down":
                            DispatchPointerDown(panel, root, state, obj);
                            break;
                        case "pointer_move":
                            DispatchPointerMove(panel, root, state, obj);
                            break;
                        case "pointer_up":
                            DispatchPointerUp(panel, root, state, obj);
                            break;
                        case "wheel":
                            DispatchWheel(panel, root, obj);
                            break;
                        case "key_down":
                            DispatchKey(panel, root, obj, isDown: true);
                            break;
                        case "key_up":
                            DispatchKey(panel, root, obj, isDown: false);
                            break;
                        case "context_menu":
                            DispatchContextMenu(panel, root, obj);
                            break;
                        case "drag_updated":
                            DispatchDrag(panel, root, obj, perform: false);
                            break;
                        case "drag_perform":
                            DispatchDrag(panel, root, obj, perform: true);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                }
            }

            if (dispatchedAny)
                EditorWindow.TickPanel(panel);
            return dispatchedAny;
        }

        static EventModifiers DecodeModifiers(JsonObject obj)
        {
            int bits = ReadInt(obj, "mods", 0);
            EventModifiers m = EventModifiers.None;
            if ((bits & 1) != 0) m |= EventModifiers.Shift;
            if ((bits & 2) != 0) m |= EventModifiers.Control;
            if ((bits & 4) != 0) m |= EventModifiers.Alt;
            if ((bits & 8) != 0) m |= EventModifiers.Command;
            return m;
        }

        static void DispatchPointerDown(Panel panel, VisualElement root, PanelInteractionState state, JsonObject obj)
        {
            float x = ReadFloat(obj, "x", 0f);
            float y = ReadFloat(obj, "y", 0f);
            int button = ReadInt(obj, "button", 0);
            int clickCount = Math.Max(1, ReadInt(obj, "clickCount", 1));
            var mods = DecodeModifiers(obj);
            var pos = new Vector2(x, y);

            state.LastPointerPos = pos;

            PointerDeviceState.SavePointerPosition(PointerId.mousePointerId, pos, panel, panel.contextType);
            PointerDeviceState.PressButton(PointerId.mousePointerId, button);

            var picked = panel.Pick(pos) ?? root;

            // Focus nearest focusable ancestor when clicking inside the panel.
            for (var cur = picked; cur != null; cur = cur.hierarchy.parent)
            {
                if (cur.focusable && cur.enabledInHierarchy)
                {
                    cur.Focus();
                    break;
                }
            }

            using (var pe = PointerDownEvent.GetPooled(EventType.MouseDown, pos, Vector2.zero, button, clickCount, mods, 0))
            {
                pe.target = picked;
                panel.SendEvent(pe);
            }
        }

        static void DispatchPointerMove(Panel panel, VisualElement root, PanelInteractionState state, JsonObject obj)
        {
            float x = ReadFloat(obj, "x", 0f);
            float y = ReadFloat(obj, "y", 0f);
            float dx = ReadFloat(obj, "dx", x - state.LastPointerPos.x);
            float dy = ReadFloat(obj, "dy", y - state.LastPointerPos.y);
            var mods = DecodeModifiers(obj);
            var pos = new Vector2(x, y);
            var delta = new Vector2(dx, dy);
            state.LastPointerPos = pos;

            PointerDeviceState.SavePointerPosition(PointerId.mousePointerId, pos, panel, panel.contextType);
            var capturing = panel.GetCapturingElement(PointerId.mousePointerId);
            var target = capturing ?? (IEventHandler)panel.Pick(pos) ?? root;

            using (var pe = PointerMoveEvent.GetPooled(EventType.MouseMove, pos, delta, -1, 0, mods, 0))
            {
                pe.target = target;
                panel.SendEvent(pe);
            }
        }

        static void DispatchPointerUp(Panel panel, VisualElement root, PanelInteractionState state, JsonObject obj)
        {
            float x = ReadFloat(obj, "x", 0f);
            float y = ReadFloat(obj, "y", 0f);
            int button = ReadInt(obj, "button", 0);
            int clickCount = Math.Max(1, ReadInt(obj, "clickCount", 1));
            var mods = DecodeModifiers(obj);
            var pos = new Vector2(x, y);
            state.LastPointerPos = pos;

            PointerDeviceState.SavePointerPosition(PointerId.mousePointerId, pos, panel, panel.contextType);
            PointerDeviceState.ReleaseButton(PointerId.mousePointerId, button);

            var capturing = panel.GetCapturingElement(PointerId.mousePointerId);
            var picked = panel.Pick(pos) ?? root;
            var target = capturing ?? picked;

            using (var pe = PointerUpEvent.GetPooled(EventType.MouseUp, pos, Vector2.zero, button, clickCount, mods, 0))
            {
                pe.target = target;
                panel.SendEvent(pe);
            }
        }

        static void DispatchWheel(Panel panel, VisualElement root, JsonObject obj)
        {
            float x = ReadFloat(obj, "x", 0f);
            float y = ReadFloat(obj, "y", 0f);
            float dx = ReadFloat(obj, "dx", 0f);
            float dy = ReadFloat(obj, "dy", 0f);
            var mods = DecodeModifiers(obj);
            var pos = new Vector2(x, y);

            PointerDeviceState.SavePointerPosition(PointerId.mousePointerId, pos, panel, panel.contextType);
            var target = panel.Pick(pos) ?? root;
            using (var we = WheelEvent.GetPooled(new Vector3(dx, dy, 0f), new Vector3(x, y, 0f), mods))
            {
                we.target = target;
                panel.SendEvent(we);
            }
        }

        static void DispatchKey(Panel panel, VisualElement root, JsonObject obj, bool isDown)
        {
            var kc = (KeyCode)ReadInt(obj, "keyCode", 0);
            string chStr = obj["char"] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : "";
            char ch = !string.IsNullOrEmpty(chStr) ? chStr[0] : '\0';
            var mods = DecodeModifiers(obj);
            IEventHandler target = panel.focusController?.focusedElement as VisualElement ?? root;

            if (isDown)
            {
                using (var ke = KeyDownEvent.GetPooled(ch, kc, mods))
                {
                    ke.target = target;
                    panel.SendEvent(ke);
                }
            }
            else
            {
                using (var ke = KeyUpEvent.GetPooled(ch, kc, mods))
                {
                    ke.target = target;
                    panel.SendEvent(ke);
                }
            }
        }

        static void DispatchContextMenu(Panel panel, VisualElement root, JsonObject obj)
        {
            float x = ReadFloat(obj, "x", 0f);
            float y = ReadFloat(obj, "y", 0f);
            var mods = DecodeModifiers(obj);
            var pos = new Vector2(x, y);
            var target = panel.Pick(pos) ?? root;
            var menu = new DropdownMenu();
            using (var trigger = MouseUpEvent.GetPooled(new Event
            {
                type = EventType.MouseUp,
                button = 1,
                mousePosition = pos,
                modifiers = mods,
            }))
            using (var ce = ContextualMenuPopulateEvent.GetPooled(trigger, menu, target, panel.contextualMenuManager))
            {
                ce.target = target;
                panel.SendEvent(ce);
            }
        }

        static void DispatchDrag(Panel panel, VisualElement root, JsonObject obj, bool perform)
        {
            float x = ReadFloat(obj, "x", 0f);
            float y = ReadFloat(obj, "y", 0f);
            var mods = DecodeModifiers(obj);
            var pos = new Vector2(x, y);
            var target = panel.Pick(pos) ?? root;
            var sys = new Event
            {
                type = perform ? EventType.DragPerform : EventType.DragUpdated,
                mousePosition = pos,
                modifiers = mods,
            };
            if (perform)
            {
                using (var de = DragPerformEvent.GetPooled(sys))
                {
                    de.target = target;
                    panel.SendEvent(de);
                }
            }
            else
            {
                using (var de = DragUpdatedEvent.GetPooled(sys))
                {
                    de.target = target;
                    panel.SendEvent(de);
                }
            }
        }

        // ── 2. Layout-Driven UI Toolkit VisualElement Stream Emitter ─────────────────────────────

        internal static List<GuiStreamCommand> RecordVisualElementCanvas(
            VisualElement root,
            Panel panel,
            float width,
            float height,
            SerializedObject serializedObject,
            int scopeId,
            IReadOnlyList<GuiStreamEvent> events,
            out bool changed)
        {
            return RecordVisualElementCanvasCore(
                root,
                panel,
                width,
                height,
                autoHeight: false,
                canvasId: "__uitk_root__",
                canvasEndId: "__uitk_root_end__",
                serializedObject,
                scopeId,
                events,
                out changed);
        }

        internal static List<GuiStreamCommand> RecordInspectorVisualElementCanvas(
            VisualElement root,
            Panel panel,
            float width,
            SerializedObject serializedObject,
            int scopeId,
            IReadOnlyList<GuiStreamEvent> events,
            out bool changed)
        {
            return RecordVisualElementCanvasCore(
                root,
                panel,
                width,
                height: 0f,
                autoHeight: true,
                canvasId: "__uitk_inspector__",
                canvasEndId: "__uitk_inspector_end__",
                serializedObject,
                scopeId,
                events,
                out changed);
        }

        static List<GuiStreamCommand> RecordVisualElementCanvasCore(
            VisualElement root,
            Panel panel,
            float width,
            float height,
            bool autoHeight,
            string canvasId,
            string canvasEndId,
            SerializedObject serializedObject,
            int scopeId,
            IReadOnlyList<GuiStreamEvent> events,
            out bool changed)
        {
            float effW = float.IsFinite(width) && width >= 64f ? width : 360f;
            if (autoHeight && panel != null && !panel.disposed && root != null)
            {
                panel.visualTree.style.width = effW;
                panel.visualTree.style.height = StyleKeyword.Auto;
                root.style.width = effW;
                root.style.height = StyleKeyword.Auto;
                root.style.flexShrink = 0f;
            }

            bool panelEventDispatched = DispatchPanelEvents(panel, root, events);
            if (!panelEventDispatched && panel != null && !panel.disposed)
                EditorWindow.TickPanel(panel);

            bool hasWidgetEvents = false;
            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    if (events[i] != null && !string.Equals(events[i].ControlId, "__uitk__", StringComparison.Ordinal))
                    {
                        hasWidgetEvents = true;
                        break;
                    }
                }
            }

            List<GuiStreamCommand> RecordOnce(IReadOnlyList<GuiStreamEvent> passEvents, out bool passChanged)
            {
                float effH = autoHeight ? MeasureRootHeight(root) : height;
                return EditorGuiStream.Record(scopeId, passEvents, () =>
                {
                    EditorGuiStream.MarkSkipAutoCanvasWrap();
                    if (root == null) return;
                    if (serializedObject != null) serializedObject.UpdateIfRequiredOrScript();

                    Color? rootBg = null;
                    var rbg = root.resolvedStyle.backgroundColor;
                    if (rbg.a > 0.01f) rootBg = rbg;

                    EditorGuiStream.Emit(new GuiStreamCommand
                    {
                        Id = canvasId,
                        Kind = "canvas_begin",
                        Rect = new Rect(0f, 0f, effW, effH),
                        Color = rootBg,
                        Value = JsonValue.Create(true),
                        Enabled = true,
                    });

                    EmitElement(root, 1f, serializedObject, skipRootSelfBox: rootBg.HasValue);

                    EditorGuiStream.Emit(new GuiStreamCommand
                    {
                        Id = canvasEndId,
                        Kind = "canvas_end",
                        Enabled = true,
                    });

                    if (serializedObject != null && GUI.changed)
                        serializedObject.ApplyModifiedProperties();
                }, out passChanged, runLayoutPass: false);
            }

            var cmds = RecordOnce(events, out changed);

            // When a widget event (e.g., tab click, foldout toggle, button action, or field edit)
            // mutated UI Toolkit state or triggered callbacks, tick the panel and re-snapshot on
            // the same frame so visibility/layout changes take effect immediately.
            if (hasWidgetEvents && changed && panel != null && !panel.disposed)
            {
                EditorWindow.TickPanel(panel);
                cmds = RecordOnce(null, out _);
            }

            if (panelEventDispatched) changed = true;
            return cmds;
        }

        static float MeasureRootHeight(VisualElement root)
        {
            if (root == null) return 24f;
            float maxY = 0f;
            var wb = root.worldBound;
            if (float.IsFinite(wb.yMax) && wb.height > 0.5f)
                maxY = MathF.Max(maxY, wb.yMax);
            AccumulateMaxY(root, ref maxY);
            if (!float.IsFinite(maxY) || maxY < 20f) return 24f;
            return MathF.Min(8192f, MathF.Ceiling(maxY + 4f));
        }

        static void AccumulateMaxY(VisualElement el, ref float maxY)
        {
            if (el == null) return;
            var rs = el.resolvedStyle;
            if (rs.display == DisplayStyle.None || !el.visible || el.disableRendering) return;
            var wb = el.worldBound;
            if (float.IsFinite(wb.yMax) && wb.height > 0.25f && wb.yMax < 16384f)
                maxY = MathF.Max(maxY, wb.yMax);
            if (el.computedValues.overflow != OverflowInternal.Visible) return;
            int count = el.hierarchy.childCount;
            for (int i = 0; i < count; i++)
                AccumulateMaxY(el.hierarchy[i], ref maxY);
        }

        static void EmitElement(VisualElement el, float parentOpacity, SerializedObject serializedObject, bool skipRootSelfBox = false)
        {
            if (el == null) return;
            var rs = el.resolvedStyle;
            if (rs.display == DisplayStyle.None || !el.visible || el.disableRendering) return;

            float opacity = parentOpacity * Mathf.Clamp01(rs.opacity);
            if (opacity <= 0.001f) return;

            var wb = el.worldBound;
            bool finiteBounds = float.IsFinite(wb.x) && float.IsFinite(wb.y) && float.IsFinite(wb.width) && float.IsFinite(wb.height);
            bool hasArea = finiteBounds && wb.width > 0.25f && wb.height > 0.25f;

            bool prevEnabled = GUI.enabled;
            GUI.enabled = prevEnabled && el.enabledSelf;
            try
            {
                // 1. Background fill, rounded border-radius, per-side borders, background-image.
                if (hasArea && !skipRootSelfBox && !IsSelfStyledInteractiveControl(el))
                {
                    EmitVisualBox(el, rs, wb, opacity);
                }

                // 2. Custom generateVisualContent (Painter2D strokes/fills, MeshGenerationContext.Allocate/DrawMesh/DrawVectorImage).
                // Skip built-in TextElement/Image/IMGUIContainer/ImmediateModeElement handlers to avoid redundant shaping or duplicate VectorImage meshes.
                if (hasArea
                    && el.generateVisualContent != null
                    && !(el is ImmediateModeElement)
                    && !(el is Image)
                    && !(el is IMGUIContainer)
                    && !(el is TextElement && ReferenceEquals(el.generateVisualContent.Target, el)))
                {
                    EmitGenerateVisualContent(el, opacity);
                }

                // 3. Specialized interactive controls & content elements at exact Yoga worldBound.
                switch (el)
                {
                    case IMGUIContainer imgui:
                    {
                        if (hasArea)
                        {
                            // Clamp negative left offsets (e.g., Unity's inspector negative margin-left
                            // on IMGUI property containers) so explicit-rect IMGUI streams do not clip.
                            float sx = MathF.Max(0f, wb.x);
                            float sw = MathF.Max(16f, wb.xMax - sx);
                            var subRect = new Rect(sx, wb.y, sw, wb.height);
                            EditorGuiStream.Emit(new GuiStreamCommand
                            {
                                Id = EditorGuiStream.NextId(),
                                Kind = "imgui_substream_begin",
                                Rect = subRect,
                                Enabled = GUI.enabled,
                            });
                            EditorGuiStream.RecordNestedImGuiBlock(subRect.width, subRect.height, () => imgui.onGUIHandler?.Invoke());
                            EditorGuiStream.Emit(new GuiStreamCommand
                            {
                                Id = EditorGuiStream.NextId(),
                                Kind = "imgui_substream_end",
                                Enabled = GUI.enabled,
                            });
                        }
                        return;
                    }
                    case HelpBox helpBox:
                    {
                        if (hasArea)
                        {
                            var mt = helpBox.messageType switch
                            {
                                HelpBoxMessageType.Warning => "warning",
                                HelpBoxMessageType.Error => "error",
                                _ => "info",
                            };
                            EditorGuiStream.Emit(new GuiStreamCommand
                            {
                                Id = EditorGuiStream.NextId(),
                                Kind = "help_box",
                                Text = helpBox.text ?? "",
                                Tooltip = helpBox.tooltip ?? "",
                                MessageType = mt,
                                Rect = wb,
                                FontSize = SanitizePositive(rs.fontSize),
                                Enabled = GUI.enabled,
                            });
                        }
                        return;
                    }
                    case EditorToolbarButton etBtn:
                    {
                        if (hasArea) EmitPositionedButton(etBtn, rs, wb, opacity, etBtn.text, etBtn.icon, "toolbar_button", etBtn.clickable);
                        return;
                    }
                    case ToolbarButton tBtn:
                    {
                        if (hasArea) EmitPositionedButton(tBtn, rs, wb, opacity, tBtn.text, null, "toolbar_button", tBtn.clickable);
                        return;
                    }
                    case Button btn:
                    {
                        if (hasArea) EmitPositionedButton(btn, rs, wb, opacity, btn.text, null, "button", btn.clickable);
                        return;
                    }
                    case EditorToolbarToggle etTog:
                    {
                        if (hasArea)
                        {
                            var icon = etTog.value ? (etTog.onIcon ?? etTog.offIcon) : (etTog.offIcon ?? etTog.onIcon);
                            string txt = !string.IsNullOrEmpty(etTog.text) ? etTog.text : (etTog.textIcon ?? "");
                            EmitPositionedToggle(etTog, rs, wb, opacity, "", txt, etTog.value, icon, "toolbar_toggle", next => etTog.value = next);
                        }
                        return;
                    }
                    case ToolbarToggle tTog:
                    {
                        if (hasArea)
                        {
                            string txt = !string.IsNullOrEmpty(tTog.text) ? tTog.text : (tTog.label ?? "");
                            EmitPositionedToggle(tTog, rs, wb, opacity, "", txt, tTog.value, null, "toolbar_toggle", next => tTog.value = next);
                        }
                        return;
                    }
                    case RadioButton radio:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(radio, radio.labelElement, radio.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedToggle(radio, rs, inRect, opacity, lbl, radio.text ?? "", radio.value, null, "toggle", next => radio.value = next);
                        }
                        return;
                    }
                    case Toggle toggle:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(toggle, toggle.labelElement, toggle.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedToggle(toggle, rs, inRect, opacity, lbl, toggle.text ?? "", toggle.value, null, "toggle", next => toggle.value = next);
                        }
                        return;
                    }
                    case Foldout foldout:
                    {
                        if (hasArea) EmitPositionedFoldout(foldout, rs, wb, opacity, serializedObject);
                        return;
                    }
                    case ToolbarSearchField tSearch:
                    {
                        if (hasArea) EmitPositionedText(tSearch, rs, wb, opacity, "Search...", tSearch.value ?? "", "search_field", next => tSearch.value = next);
                        return;
                    }
                    case ToolbarMenu tMenu:
                    {
                        if (hasArea) EmitPositionedToolbarMenu(tMenu, rs, wb, opacity);
                        return;
                    }
                    case TextField textField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(textField, textField.labelElement, textField.visualInput, wb, opacity, out var inRect, out var lbl, out var bgTint);
                            EmitPositionedText(textField, rs, inRect, opacity, lbl, textField.value ?? "", textField.multiline ? "text_area" : "text", next => textField.value = next, bgTint);
                        }
                        return;
                    }
                    case FloatField floatField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(floatField, floatField.labelElement, floatField.visualInput, wb, opacity, out var inRect, out var lbl, out var bgTint);
                            EmitPositionedFloat(floatField, rs, inRect, lbl, floatField.value, next => floatField.value = next, bgTint);
                        }
                        return;
                    }
                    case DoubleField doubleField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(doubleField, doubleField.labelElement, doubleField.visualInput, wb, opacity, out var inRect, out var lbl, out var bgTint);
                            EmitPositionedDouble(doubleField, rs, inRect, lbl, doubleField.value, next => doubleField.value = next, bgTint);
                        }
                        return;
                    }
                    case IntegerField intField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(intField, intField.labelElement, intField.visualInput, wb, opacity, out var inRect, out var lbl, out var bgTint);
                            EmitPositionedInt(intField, rs, inRect, lbl, intField.value, next => intField.value = next, bgTint);
                        }
                        return;
                    }
                    case LongField longField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(longField, longField.labelElement, longField.visualInput, wb, opacity, out var inRect, out var lbl, out var bgTint);
                            EmitPositionedLong(longField, rs, inRect, lbl, longField.value, next => longField.value = next, bgTint);
                        }
                        return;
                    }
                    case UnsignedIntegerField uintField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(uintField, uintField.labelElement, uintField.visualInput, wb, opacity, out var inRect, out var lbl, out var bgTint);
                            EmitPositionedLong(uintField, rs, inRect, lbl, uintField.value, next => uintField.value = (uint)Math.Max(0L, next), bgTint);
                        }
                        return;
                    }
                    case UnsignedLongField ulongField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(ulongField, ulongField.labelElement, ulongField.visualInput, wb, opacity, out var inRect, out var lbl, out var bgTint);
                            EmitPositionedLong(ulongField, rs, inRect, lbl, (long)Math.Min(ulongField.value, long.MaxValue), next => ulongField.value = (ulong)Math.Max(0L, next), bgTint);
                        }
                        return;
                    }
                    case Slider slider:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(slider, slider.labelElement, slider.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedSlider(slider, rs, inRect, lbl, slider.value, slider.lowValue, slider.highValue, next => slider.value = next);
                        }
                        return;
                    }
                    case SliderInt sliderInt:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(sliderInt, sliderInt.labelElement, sliderInt.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedIntSlider(sliderInt, rs, inRect, lbl, sliderInt.value, sliderInt.lowValue, sliderInt.highValue, next => sliderInt.value = next);
                        }
                        return;
                    }
                    case MinMaxSlider minMaxSlider:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(minMaxSlider, minMaxSlider.labelElement, minMaxSlider.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedMinMaxSlider(minMaxSlider, rs, inRect, lbl);
                        }
                        return;
                    }
                    case ColorField colorField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(colorField, colorField.labelElement, colorField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedColor(colorField, rs, inRect, lbl, colorField.value, next => colorField.value = next);
                        }
                        return;
                    }
                    case EnumFlagsField enumFlagsField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(enumFlagsField, enumFlagsField.labelElement, enumFlagsField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedEnumFlags(enumFlagsField, rs, inRect, lbl);
                        }
                        return;
                    }
                    case EnumField enumField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(enumField, enumField.labelElement, enumField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedEnum(enumField, rs, inRect, lbl);
                        }
                        return;
                    }
                    case LayerMaskField layerMaskField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(layerMaskField, layerMaskField.labelElement, layerMaskField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedMask(layerMaskField, rs, inRect, lbl, layerMaskField.value, layerMaskField.choices, next => layerMaskField.value = next);
                        }
                        return;
                    }
                    case MaskField maskField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(maskField, maskField.labelElement, maskField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedMask(maskField, rs, inRect, lbl, maskField.value, maskField.choices, next => maskField.value = next);
                        }
                        return;
                    }
                    case LayerField layerField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(layerField, layerField.labelElement, layerField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedLayerField(layerField, rs, inRect, lbl);
                        }
                        return;
                    }
                    case TagField tagField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(tagField, tagField.labelElement, tagField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedDropdown(tagField, rs, inRect, lbl, tagField.index, tagField.choices, tagField.value ?? "", nextIdx => tagField.index = nextIdx);
                        }
                        return;
                    }
                    case DropdownField dropdownField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(dropdownField, dropdownField.labelElement, dropdownField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedDropdown(dropdownField, rs, inRect, lbl, dropdownField.index, dropdownField.choices, dropdownField.value ?? "", nextIdx => dropdownField.index = nextIdx);
                        }
                        return;
                    }
                    case ObjectField objField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(objField, objField.labelElement, objField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedObjectField(objField, rs, inRect, lbl);
                        }
                        return;
                    }
                    case CurveField curveField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(curveField, curveField.labelElement, curveField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedCurveField(curveField, rs, inRect, lbl);
                        }
                        return;
                    }
                    case GradientField gradientField:
                    {
                        if (hasArea)
                        {
                            ResolveBaseFieldLayout(gradientField, gradientField.labelElement, gradientField.visualInput, wb, opacity, out var inRect, out var lbl, out _);
                            EmitPositionedGradientField(gradientField, rs, inRect, lbl);
                        }
                        return;
                    }
                    case ProgressBar progressBar:
                    {
                        if (hasArea) EmitPositionedProgressBar(progressBar, rs, wb, opacity);
                        return;
                    }
                    case Image img:
                    {
                        if (hasArea) EmitPositionedImage(img, wb, opacity);
                        return;
                    }
                    case PropertyField propField:
                    {
                        if (propField.hierarchy.childCount > 0)
                        {
                            EmitHierarchyChildren(propField, rs, wb, hasArea, opacity, serializedObject);
                            return;
                        }
                        var so = propField.serializedObject ?? serializedObject;
                        if (hasArea && so != null && !string.IsNullOrEmpty(propField.bindingPath))
                        {
                            bool ownSo = !ReferenceEquals(so, serializedObject);
                            if (ownSo) so.UpdateIfRequiredOrScript();
                            var prop = so.FindProperty(propField.bindingPath);
                            if (prop != null)
                            {
                                bool prevGuiChanged = GUI.changed;
                                EditorGuiStream.Emit(new GuiStreamCommand
                                {
                                    Id = EditorGuiStream.NextId(),
                                    Kind = "imgui_substream_begin",
                                    Rect = wb,
                                    Enabled = GUI.enabled,
                                });
                                GUIContent lbl = string.IsNullOrEmpty(propField.label) ? null : new GUIContent(propField.label);
                                EditorGUILayout.PropertyField(prop, lbl, includeChildren: true);
                                EditorGuiStream.Emit(new GuiStreamCommand
                                {
                                    Id = EditorGuiStream.NextId(),
                                    Kind = "imgui_substream_end",
                                    Enabled = GUI.enabled,
                                });
                                if (ownSo && GUI.changed)
                                    so.ApplyModifiedProperties();
                                if (prevGuiChanged) GUI.changed = true;
                            }
                        }
                        return;
                    }
                    case TextElement textEl:
                    {
                        if (hasArea && !string.IsNullOrEmpty(textEl.text))
                            EmitPositionedLabel(textEl, rs, wb, opacity, textEl.text);
                        if (textEl.hierarchy.childCount > 0)
                            EmitHierarchyChildren(textEl, rs, wb, hasArea, opacity, serializedObject);
                        return;
                    }
                    case ScrollView scrollView:
                    {
                        EmitHierarchyChildren(scrollView, rs, wb, hasArea, opacity, serializedObject);
                        if (hasArea) EmitScrollViewThumbOverlay(scrollView, wb, opacity);
                        return;
                    }
                    default:
                    {
                        EmitHierarchyChildren(el, rs, wb, hasArea, opacity, serializedObject);
                        return;
                    }
                }
            }
            finally
            {
                GUI.enabled = prevEnabled;
            }
        }

        static bool IsSelfStyledInteractiveControl(VisualElement el) =>
            el is Button
            || el is Toggle
            || el is RadioButton
            || el is TextField
            || el is FloatField
            || el is DoubleField
            || el is IntegerField
            || el is LongField
            || el is UnsignedIntegerField
            || el is UnsignedLongField
            || el is Slider
            || el is SliderInt
            || el is MinMaxSlider
            || el is HelpBox
            || el is ColorField
            || el is EnumField
            || el is EnumFlagsField
            || el is DropdownField
            || el is LayerField
            || el is TagField
            || el is MaskField
            || el is ObjectField
            || el is CurveField
            || el is GradientField
            || el is ProgressBar
            || el is ToolbarSearchField
            || el is ToolbarMenu;

        static void EmitHierarchyChildren(
            VisualElement el,
            IResolvedStyle rs,
            Rect wb,
            bool hasArea,
            float opacity,
            SerializedObject serializedObject)
        {
            int count = el.hierarchy.childCount;
            if (count == 0) return;

            bool clip = hasArea && el.computedValues.overflow != OverflowInternal.Visible;
            if (clip)
            {
                var clipRect = InsetByBorder(wb, rs);
                EditorGuiStream.Emit(new GuiStreamCommand
                {
                    Id = EditorGuiStream.NextId(),
                    Kind = "clip_begin",
                    Rect = clipRect,
                    Enabled = true,
                });
            }

            for (int i = 0; i < count; i++)
                EmitElement(el.hierarchy[i], opacity, serializedObject);

            if (clip)
            {
                EditorGuiStream.Emit(new GuiStreamCommand
                {
                    Id = EditorGuiStream.NextId(),
                    Kind = "clip_end",
                    Enabled = true,
                });
            }
        }

        static Rect InsetByBorder(Rect wb, IResolvedStyle rs)
        {
            float bl = SanitizePositive(rs.borderLeftWidth);
            float bt = SanitizePositive(rs.borderTopWidth);
            float br = SanitizePositive(rs.borderRightWidth);
            float bb = SanitizePositive(rs.borderBottomWidth);
            return new Rect(
                wb.x + bl,
                wb.y + bt,
                MathF.Max(0f, wb.width - bl - br),
                MathF.Max(0f, wb.height - bt - bb));
        }

        static Rect InsetByPaddingAndBorder(Rect wb, IResolvedStyle rs)
        {
            float l = SanitizePositive(rs.borderLeftWidth) + SanitizePositive(rs.paddingLeft);
            float t = SanitizePositive(rs.borderTopWidth) + SanitizePositive(rs.paddingTop);
            float r = SanitizePositive(rs.borderRightWidth) + SanitizePositive(rs.paddingRight);
            float b = SanitizePositive(rs.borderBottomWidth) + SanitizePositive(rs.paddingBottom);
            float w = wb.width - l - r;
            float h = wb.height - t - b;
            if (w <= 2f || h <= 2f) return wb;
            return new Rect(wb.x + l, wb.y + t, w, h);
        }

        static void EmitVisualBox(VisualElement el, IResolvedStyle rs, Rect wb, float opacity)
        {
            var bg = rs.backgroundColor;
            bg.a *= opacity;

            float bt = SanitizePositive(rs.borderTopWidth);
            float br = SanitizePositive(rs.borderRightWidth);
            float bb = SanitizePositive(rs.borderBottomWidth);
            float bl = SanitizePositive(rs.borderLeftWidth);
            bool hasBorder = bt > 0.01f || br > 0.01f || bb > 0.01f || bl > 0.01f;

            if (bg.a > 0.002f || hasBorder)
            {
                var cmd = new GuiStreamCommand
                {
                    Id = EditorGuiStream.NextId(),
                    Kind = "rect_fill",
                    Rect = wb,
                    Color = bg.a > 0.002f ? bg : (Color?)null,
                    CornerRadii = ExtractCornerRadii(rs),
                    Enabled = GUI.enabled,
                };
                if (hasBorder)
                {
                    var ct = rs.borderTopColor; ct.a *= opacity;
                    var cr = rs.borderRightColor; cr.a *= opacity;
                    var cb = rs.borderBottomColor; cb.a *= opacity;
                    var cl = rs.borderLeftColor; cl.a *= opacity;
                    cmd.BorderWidths = new Vector4(bt, br, bb, bl);
                    cmd.BorderColors = new[] { ct, cr, cb, cl };
                }
                EditorGuiStream.Emit(cmd);
            }

            // Background image (Texture2D, Sprite, RenderTexture, or VectorImage).
            var bgImg = rs.backgroundImage;
            var tint = rs.unityBackgroundImageTintColor;
            if (tint.a <= 0f && tint.r == 0f && tint.g == 0f && tint.b == 0f) tint = Color.white;
            tint.a *= opacity;

            if (bgImg.vectorImage != null)
            {
                var positions = s_MeshPositions ??= new List<Vector2>(256);
                var colors = s_MeshColors ??= new List<Color32>(256);
                var indices = s_MeshIndices ??= new List<int>(384);
                if (UaPainter.CaptureVectorImageBackground(el, bgImg.vectorImage, ScaleMode.ScaleToFit, tint, opacity, positions, colors, indices))
                    EmitCapturedMesh(positions, colors, indices);
            }
            else
            {
                Texture texObj = (Texture)bgImg.texture ?? (Texture)bgImg.renderTexture ?? (bgImg.sprite != null ? (Texture)bgImg.sprite.texture : null);
                if (texObj != null)
                {
                    Rect uv = new Rect(0f, 0f, 1f, 1f);
                    if (bgImg.sprite != null && bgImg.sprite.texture != null && bgImg.sprite.texture.width > 0 && bgImg.sprite.texture.height > 0)
                    {
                        var sr = bgImg.sprite.textureRect;
                        float tw = bgImg.sprite.texture.width;
                        float th = bgImg.sprite.texture.height;
                        uv = new Rect(sr.x / tw, 1f - (sr.yMax / th), sr.width / tw, sr.height / th);
                    }
                    var tex = EditorGuiStream.PublishTexture(texObj, uv, tint, channelMask: 6, mipLevel: 0f);
                    if (tex != null)
                    {
                        EditorGuiStream.Emit(new GuiStreamCommand
                        {
                            Id = EditorGuiStream.NextId(),
                            Kind = "texture",
                            Rect = wb,
                            Texture = tex,
                            Enabled = GUI.enabled,
                        });
                    }
                }
            }
        }

        static void EmitGenerateVisualContent(VisualElement el, float opacity)
        {
            var positions = s_MeshPositions ??= new List<Vector2>(256);
            var colors = s_MeshColors ??= new List<Color32>(256);
            var indices = s_MeshIndices ??= new List<int>(384);
            if (UaPainter.CaptureGenerateVisualContent(el, opacity, positions, colors, indices))
                EmitCapturedMesh(positions, colors, indices);
        }

        static void EmitCapturedMesh(List<Vector2> positions, List<Color32> colors, List<int> indices)
        {
            int vCount = positions.Count;
            int iCount = indices.Count;
            if (vCount == 0 || iCount < 3) return;
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = EditorGuiStream.NextId(),
                Kind = "mesh",
                Enabled = true,
                Mesh = new GuiStreamMesh
                {
                    Positions = positions.ToArray(),
                    Colors = colors.ToArray(),
                    Indices = indices.ToArray(),
                },
            });
        }

        static void EmitPositionedLabel(VisualElement el, IResolvedStyle rs, Rect wb, float opacity, string text)
        {
            var col = rs.color;
            if (col.a <= 0.001f && col.r == 0f && col.g == 0f && col.b == 0f)
                col = new Color(0.84f, 0.84f, 0.84f, 1f);
            col.a *= opacity;

            var style = rs.unityFontStyleAndWeight;
            bool bold = style == FontStyle.Bold || style == FontStyle.BoldAndItalic;
            bool italic = style == FontStyle.Italic || style == FontStyle.BoldAndItalic;
            var dst = InsetByPaddingAndBorder(wb, rs);

            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = EditorGuiStream.NextId(),
                Kind = "label",
                Text = text,
                Tooltip = el.tooltip ?? "",
                Rect = dst,
                Color = col,
                Bold = bold,
                Italic = italic,
                Wrap = rs.whiteSpace == WhiteSpace.Normal,
                FontSize = SanitizePositive(rs.fontSize),
                TextAlign = (byte)rs.unityTextAlign,
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedButton(
            VisualElement el,
            IResolvedStyle rs,
            Rect wb,
            float opacity,
            string text,
            Texture2D icon,
            string kind,
            Clickable clickable)
        {
            string id = EditorGuiStream.NextId();
            var bg = rs.backgroundColor;
            bg.a *= opacity;
            var cmd = new GuiStreamCommand
            {
                Id = id,
                Kind = kind,
                Label = text ?? "",
                Text = text ?? "",
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                Texture = EditorGuiStream.PublishIcon(icon),
                Color = bg.a > 0.01f ? bg : (Color?)null,
                CornerRadii = ExtractCornerRadii(rs),
                FontSize = SanitizePositive(rs.fontSize),
                Enabled = GUI.enabled,
            };
            AttachBorders(cmd, rs, opacity);
            EditorGuiStream.Emit(cmd);

            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev)
                && (string.Equals(ev.Kind, "click", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ev.Kind, "change", StringComparison.OrdinalIgnoreCase)))
            {
                clickable?.SimulateSingleClick(null);
                EditorGuiStream.MarkChanged();
            }

            // If button hosts custom icon/visual children (e.g. RenderGraphViewer / MemoryProfiler toolbar icon buttons), render them cleanly too.
            if (el.hierarchy.childCount > 0)
            {
                for (int i = 0; i < el.hierarchy.childCount; i++)
                {
                    var ch = el.hierarchy[i];
                    if (ch is TextElement te && string.Equals(te.text, text, StringComparison.Ordinal))
                        continue;
                    EmitElement(ch, opacity, null);
                }
            }
        }

        static void EmitPositionedToggle(
            VisualElement el,
            IResolvedStyle rs,
            Rect wb,
            float opacity,
            string label,
            string text,
            bool value,
            Texture2D icon,
            string kind,
            Action<bool> setter)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadBool(ev.Value, out bool next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            var bg = rs.backgroundColor;
            bg.a *= opacity;
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = kind,
                Label = label ?? "",
                Text = text ?? "",
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                Texture = EditorGuiStream.PublishIcon(icon),
                Color = bg.a > 0.01f ? bg : (Color?)null,
                CornerRadii = ExtractCornerRadii(rs),
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedFoldout(Foldout foldout, IResolvedStyle rs, Rect wb, float opacity, SerializedObject serializedObject)
        {
            string id = EditorGuiStream.NextId();
            bool open = foldout.value;
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadBool(ev.Value, out bool next))
            {
                bool expanding = !open && next;
                foldout.value = next;
                open = foldout.value;
                EditorGuiStream.MarkChanged();
                if (expanding && foldout.elementPanel is Panel fp && !fp.disposed)
                    EditorWindow.TickPanel(fp);
            }

            Rect headerRect = new Rect(wb.x, wb.y, wb.width, MathF.Min(22f, wb.height));
            if (foldout.hierarchy.childCount > 0)
            {
                var togWb = foldout.hierarchy[0].worldBound;
                if (float.IsFinite(togWb.width) && togWb.width > 4f && togWb.height > 4f)
                    headerRect = togWb;
            }

            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "foldout",
                Label = foldout.text ?? "",
                Tooltip = foldout.tooltip ?? "",
                Rect = headerRect,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(open),
                Enabled = GUI.enabled,
            });

            if (open)
            {
                var content = foldout.contentContainer;
                if (content != null && !ReferenceEquals(content, foldout))
                    EmitElement(content, opacity, serializedObject);
                else
                {
                    for (int i = 0; i < foldout.childCount; i++)
                        EmitElement(foldout[i], opacity, serializedObject);
                }
            }
        }

        static void ResolveBaseFieldLayout(
            VisualElement field,
            Label labelEl,
            VisualElement inputEl,
            Rect wb,
            float opacity,
            out Rect inputRect,
            out string fallbackLabel,
            out Color? inputBgTint)
        {
            inputBgTint = null;
            if (inputEl != null)
            {
                var bg = inputEl.resolvedStyle.backgroundColor;
                if (bg.a > 0.01f && inputEl.style.backgroundColor.keyword == StyleKeyword.Undefined)
                {
                    bg.a *= opacity;
                    inputBgTint = bg;
                }
            }
            bool hasLabel = labelEl != null && labelEl.parent != null && !string.IsNullOrEmpty(labelEl.text)
                && labelEl.resolvedStyle.display != DisplayStyle.None && labelEl.visible;
            if (hasLabel && inputEl != null)
            {
                var lwb = labelEl.worldBound;
                var iwb = inputEl.worldBound;
                if (float.IsFinite(lwb.x) && float.IsFinite(lwb.width) && lwb.width > 1f && lwb.height > 1f
                    && float.IsFinite(iwb.x) && float.IsFinite(iwb.width) && iwb.width > 8f && iwb.height > 1f)
                {
                    EmitPositionedLabel(labelEl, labelEl.resolvedStyle, lwb, opacity, labelEl.text);
                    inputRect = iwb;
                    fallbackLabel = "";
                    return;
                }
            }
            inputRect = wb;
            fallbackLabel = hasLabel ? labelEl.text : "";
        }

        static void EmitPositionedText(VisualElement el, IResolvedStyle rs, Rect wb, float opacity, string label, string value, string kind, Action<string> setter, Color? bgTint = null)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadString(ev.Value, out string next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = kind,
                Label = label ?? "",
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                Color = bgTint,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(value ?? ""),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedFloat(VisualElement el, IResolvedStyle rs, Rect wb, string label, float value, Action<float> setter, Color? bgTint = null)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadFloat(ev.Value, out float next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "float",
                Label = label,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                Color = bgTint,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(float.IsFinite(value) ? value : 0f),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedDouble(VisualElement el, IResolvedStyle rs, Rect wb, string label, double value, Action<double> setter, Color? bgTint = null)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadDouble(ev.Value, out double next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "double",
                Label = label,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                Color = bgTint,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(double.IsFinite(value) ? value : 0.0),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedInt(VisualElement el, IResolvedStyle rs, Rect wb, string label, int value, Action<int> setter, Color? bgTint = null)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadInt(ev.Value, out int next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "int",
                Label = label,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                Color = bgTint,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedLong(VisualElement el, IResolvedStyle rs, Rect wb, string label, long value, Action<long> setter, Color? bgTint = null)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadLong(ev.Value, out long next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "long",
                Label = label,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                Color = bgTint,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(value),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedSlider(VisualElement el, IResolvedStyle rs, Rect wb, string label, float value, float low, float high, Action<float> setter)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadFloat(ev.Value, out float next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            double safeLow = float.IsFinite(low) ? low : 0.0;
            double safeHigh = float.IsFinite(high) ? high : Math.Max(safeLow + 1.0, 1.0);
            double safeVal = float.IsFinite(value) ? value : safeLow;
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "slider",
                Label = label,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(safeVal),
                Min = safeLow,
                Max = safeHigh,
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedIntSlider(VisualElement el, IResolvedStyle rs, Rect wb, string label, int value, int low, int high, Action<int> setter)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadInt(ev.Value, out int next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "int_slider",
                Label = label,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(value),
                Min = low,
                Max = high,
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedMinMaxSlider(MinMaxSlider slider, IResolvedStyle rs, Rect wb, string label)
        {
            string id = EditorGuiStream.NextId();
            var val = slider.value;
            float low = float.IsFinite(slider.lowLimit) ? slider.lowLimit : 0f;
            float high = float.IsFinite(slider.highLimit) ? slider.highLimit : MathF.Max(low + 1f, 1f);
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && ev.Value is JsonObject obj
                && EditorGuiStream.TryReadFloat(obj["x"], out float nx)
                && EditorGuiStream.TryReadFloat(obj["y"], out float ny))
            {
                val = new Vector2(Mathf.Clamp(nx, low, high), Mathf.Clamp(Mathf.Max(nx, ny), low, high));
                slider.value = val;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "min_max_slider",
                Label = label,
                Tooltip = slider.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = new JsonObject
                {
                    ["x"] = float.IsFinite(val.x) ? val.x : low,
                    ["y"] = float.IsFinite(val.y) ? val.y : high,
                },
                Min = low,
                Max = high,
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedColor(VisualElement el, IResolvedStyle rs, Rect wb, string label, Color value, Action<Color> setter)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadColor(ev.Value, out Color next))
            {
                setter(next);
                value = next;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "color",
                Label = label,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = new JsonObject
                {
                    ["r"] = value.r,
                    ["g"] = value.g,
                    ["b"] = value.b,
                    ["a"] = value.a,
                },
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedEnum(EnumField enumField, IResolvedStyle rs, Rect wb, string label)
        {
            var curVal = enumField.value;
            if (curVal == null) return;
            var enumType = curVal.GetType();
            var values = Enum.GetValues(enumType);
            var names = Enum.GetNames(enumType);
            int curIdx = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (Equals(values.GetValue(i), curVal)) { curIdx = i; break; }
            }
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadInt(ev.Value, out int nextIdx)
                && nextIdx >= 0 && nextIdx < values.Length)
            {
                enumField.value = (Enum)values.GetValue(nextIdx);
                curIdx = nextIdx;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "enum_popup",
                Label = label,
                Tooltip = enumField.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(curIdx),
                Options = names,
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedEnumFlags(EnumFlagsField enumFlagsField, IResolvedStyle rs, Rect wb, string label)
        {
            var curVal = enumFlagsField.value;
            if (curVal == null) return;
            var enumType = curVal.GetType();
            var rawNames = Enum.GetNames(enumType);
            var rawValues = Enum.GetValues(enumType);
            var flagNames = new List<string>(rawNames.Length);
            var flagBits = new List<long>(rawNames.Length);
            for (int i = 0; i < rawNames.Length && flagNames.Count < 32; i++)
            {
                long bv = Convert.ToInt64(rawValues.GetValue(i));
                if (bv == 0 || bv == -1) continue;
                flagNames.Add(rawNames[i]);
                flagBits.Add(bv);
            }
            long curRaw = Convert.ToInt64(curVal);
            int uiMask = 0;
            for (int i = 0; i < flagBits.Count; i++)
            {
                if ((curRaw & flagBits[i]) == flagBits[i])
                    uiMask |= 1 << i;
            }
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadInt(ev.Value, out int nextUiMask))
            {
                long nextRaw = 0;
                for (int i = 0; i < flagBits.Count; i++)
                {
                    if ((nextUiMask & (1 << i)) != 0)
                        nextRaw |= flagBits[i];
                }
                var underlying = Enum.GetUnderlyingType(enumType);
                object typed = underlying == typeof(ulong)
                    ? (object)unchecked((ulong)nextRaw)
                    : Convert.ChangeType(nextRaw, underlying);
                enumFlagsField.value = (Enum)Enum.ToObject(enumType, typed);
                uiMask = nextUiMask;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "mask",
                Label = label,
                Tooltip = enumFlagsField.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(uiMask),
                Options = flagNames.ToArray(),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedMask(VisualElement el, IResolvedStyle rs, Rect wb, string label, int mask, List<string> choices, Action<int> setter)
        {
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadInt(ev.Value, out int next))
            {
                setter(next);
                mask = next;
                EditorGuiStream.MarkChanged();
            }
            var opts = choices != null ? choices.ToArray() : Array.Empty<string>();
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "mask",
                Label = label,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(mask),
                Options = opts,
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedLayerField(LayerField layerField, IResolvedStyle rs, Rect wb, string label)
        {
            var names = new string[32];
            for (int i = 0; i < 32; i++)
            {
                string n = LayerMask.LayerToName(i);
                names[i] = string.IsNullOrEmpty(n) ? $"Layer {i}" : n;
            }
            int cur = Math.Clamp(layerField.value, 0, 31);
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadInt(ev.Value, out int next)
                && next >= 0 && next < 32)
            {
                layerField.value = next;
                cur = next;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "popup",
                Label = label,
                Tooltip = layerField.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(cur),
                Options = names,
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedDropdown(
            VisualElement el,
            IResolvedStyle rs,
            Rect wb,
            string label,
            int index,
            List<string> choices,
            string fallbackText,
            Action<int> setter)
        {
            var opts = choices != null ? choices.ToArray() : Array.Empty<string>();
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadInt(ev.Value, out int nextIdx)
                && nextIdx >= 0 && nextIdx < opts.Length)
            {
                setter(nextIdx);
                index = nextIdx;
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "popup",
                Label = label,
                Text = fallbackText,
                Tooltip = el.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(Math.Max(0, index)),
                Options = opts,
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedToolbarMenu(ToolbarMenu tMenu, IResolvedStyle rs, Rect wb, float opacity)
        {
            tMenu.menu?.PrepareForDisplay(null);
            var items = tMenu.menu?.MenuItems();
            var actions = new List<DropdownMenuAction>();
            var names = new List<string>();
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] is DropdownMenuAction act
                        && (act.status & DropdownMenuAction.Status.Hidden) == 0
                        && (act.status & DropdownMenuAction.Status.Disabled) == 0)
                    {
                        actions.Add(act);
                        names.Add(act.name ?? "");
                    }
                }
            }
            string id = EditorGuiStream.NextId();
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev) && EditorGuiStream.TryReadInt(ev.Value, out int picked)
                && picked >= 0 && picked < actions.Count)
            {
                actions[picked].Execute();
                EditorGuiStream.MarkChanged();
            }
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = names.Count > 0 ? "popup" : "dropdown_button",
                Label = "",
                Text = tMenu.text ?? "",
                Tooltip = tMenu.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(-1),
                Options = names.ToArray(),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedObjectField(ObjectField objField, IResolvedStyle rs, Rect wb, string label)
        {
            string id = EditorGuiStream.NextId();
            var obj = objField.value;
            var objType = objField.objectType;
            if (GUI.enabled && EditorGuiStream.TryConsumeEvent(id, out var ev))
            {
                if (ev.Value == null)
                {
                    objField.value = null;
                    obj = null;
                    EditorGuiStream.MarkChanged();
                }
                else if (ev.Value is JsonObject asset && EditorGuiStream.TryReadString(asset["assetPath"], out string path))
                {
                    var found = AssetDatabase.LoadAssetAtPath(path, objType ?? typeof(Object));
                    if (found != null && (objType == null || objType.IsInstanceOfType(found)))
                    {
                        objField.value = found;
                        obj = found;
                        EditorGuiStream.MarkChanged();
                    }
                }
                else if (EditorGuiStream.TryReadInt(ev.Value, out int instanceId))
                {
                    var found = instanceId == 0 ? null : ObjectRegistry.FindById(instanceId);
                    if (found == null || objType == null || objType.IsInstanceOfType(found))
                    {
                        objField.value = found;
                        obj = found;
                        EditorGuiStream.MarkChanged();
                    }
                }
            }
            bool alive = obj != null && !obj.m_Destroyed;
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = id,
                Kind = "object_field",
                Label = label,
                Tooltip = objField.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                ObjectType = objType?.Name ?? "Object",
                Value = new JsonObject
                {
                    ["name"] = alive ? (obj.name ?? "") : "",
                    ["instanceId"] = alive ? obj.GetInstanceID() : 0,
                    ["missing"] = obj != null && obj.m_Destroyed,
                },
                Enabled = GUI.enabled,
            });
        }

        internal static float[] SampleCurvePoints(AnimationCurve curve)
        {
            if (curve == null || curve.length == 0) return null;
            const int samples = 24;
            float tMin = curve[0].time;
            float tMax = curve[curve.length - 1].time;
            if (tMax - tMin < 1e-4f) { tMin = 0f; tMax = 1f; }
            float vMin = float.MaxValue, vMax = float.MinValue;
            var vals = new float[samples];
            for (int i = 0; i < samples; i++)
            {
                float t = Mathf.Lerp(tMin, tMax, i / (float)(samples - 1));
                float v = curve.Evaluate(t);
                if (!float.IsFinite(v)) v = 0f;
                vals[i] = v;
                if (v < vMin) vMin = v;
                if (v > vMax) vMax = v;
            }
            if (vMax - vMin < 1e-4f) { vMin -= 0.5f; vMax += 0.5f; }
            var pts = new float[samples * 2];
            for (int i = 0; i < samples; i++)
            {
                pts[i * 2] = i / (float)(samples - 1);
                pts[i * 2 + 1] = (vals[i] - vMin) / (vMax - vMin);
            }
            return pts;
        }

        internal static JsonArray SampleGradientStops(Gradient grad)
        {
            var stops = new JsonArray();
            if (grad != null)
            {
                const int count = 8;
                for (int i = 0; i < count; i++)
                {
                    float t = i / (float)(count - 1);
                    var c = grad.Evaluate(t);
                    stops.Add(new JsonObject
                    {
                        ["t"] = t,
                        ["r"] = c.r,
                        ["g"] = c.g,
                        ["b"] = c.b,
                        ["a"] = c.a,
                    });
                }
            }
            return stops;
        }

        static void EmitPositionedCurveField(CurveField curveField, IResolvedStyle rs, Rect wb, string label)
        {
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = EditorGuiStream.NextId(),
                Kind = "curve",
                Label = label,
                Tooltip = curveField.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Color = new Color(0.35f, 0.88f, 0.48f, 1f),
                Points = SampleCurvePoints(curveField.value),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedGradientField(GradientField gradientField, IResolvedStyle rs, Rect wb, string label)
        {
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = EditorGuiStream.NextId(),
                Kind = "gradient",
                Label = label,
                Tooltip = gradientField.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = SampleGradientStops(gradientField.value),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedProgressBar(ProgressBar progressBar, IResolvedStyle rs, Rect wb, float opacity)
        {
            float span = MathF.Max(1e-4f, progressBar.highValue - progressBar.lowValue);
            float frac = Mathf.Clamp01((progressBar.value - progressBar.lowValue) / span);
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = EditorGuiStream.NextId(),
                Kind = "progress_bar",
                Text = progressBar.title ?? "",
                Tooltip = progressBar.tooltip ?? "",
                Rect = wb,
                FontSize = SanitizePositive(rs.fontSize),
                Value = JsonValue.Create(frac),
                Enabled = GUI.enabled,
            });
        }

        static void EmitPositionedImage(Image img, Rect wb, float opacity)
        {
            var tint = img.tintColor;
            tint.a *= opacity;
            if (img.vectorImage != null)
            {
                var positions = s_MeshPositions ??= new List<Vector2>(256);
                var colors = s_MeshColors ??= new List<Color32>(256);
                var indices = s_MeshIndices ??= new List<int>(384);
                if (UaPainter.CaptureVectorImageBackground(img, img.vectorImage, img.scaleMode, tint, opacity, positions, colors, indices))
                    EmitCapturedMesh(positions, colors, indices);
                return;
            }
            Texture texObj = img.image ?? (img.sprite != null ? img.sprite.texture : null);
            if (texObj == null) return;
            Rect dst = wb;
            Rect uv = img.uv;
            if (texObj.width > 0 && texObj.height > 0 && wb.width > 0.5f && wb.height > 0.5f)
            {
                float uvW = float.IsFinite(uv.width) && MathF.Abs(uv.width) > 1e-4f ? MathF.Abs(uv.width) : 1f;
                float uvH = float.IsFinite(uv.height) && MathF.Abs(uv.height) > 1e-4f ? MathF.Abs(uv.height) : 1f;
                float srcAspect = (texObj.width * uvW) / MathF.Max(1f, texObj.height * uvH);
                float dstAspect = wb.width / wb.height;
                if (float.IsFinite(srcAspect) && srcAspect > 1e-5f && float.IsFinite(dstAspect) && dstAspect > 1e-5f)
                {
                    if (img.scaleMode == ScaleMode.ScaleToFit && MathF.Abs(srcAspect - dstAspect) > 1e-3f)
                    {
                        if (dstAspect > srcAspect)
                        {
                            float fittedW = wb.height * srcAspect;
                            dst = new Rect(wb.x + (wb.width - fittedW) * 0.5f, wb.y, fittedW, wb.height);
                        }
                        else
                        {
                            float fittedH = wb.width / srcAspect;
                            dst = new Rect(wb.x, wb.y + (wb.height - fittedH) * 0.5f, wb.width, fittedH);
                        }
                    }
                    else if (img.scaleMode == ScaleMode.ScaleAndCrop && MathF.Abs(srcAspect - dstAspect) > 1e-3f)
                    {
                        if (srcAspect > dstAspect)
                        {
                            float keep = dstAspect / srcAspect;
                            float inset = (1f - keep) * 0.5f * uv.width;
                            uv = new Rect(uv.x + inset, uv.y, uv.width * keep, uv.height);
                        }
                        else
                        {
                            float keep = srcAspect / dstAspect;
                            float inset = (1f - keep) * 0.5f * uv.height;
                            uv = new Rect(uv.x, uv.y + inset, uv.width, uv.height * keep);
                        }
                    }
                }
            }
            var tex = EditorGuiStream.PublishTexture(texObj, uv, tint, channelMask: 6, mipLevel: 0f);
            if (tex != null)
            {
                EditorGuiStream.Emit(new GuiStreamCommand
                {
                    Id = EditorGuiStream.NextId(),
                    Kind = "texture",
                    Tooltip = img.tooltip ?? "",
                    Rect = dst,
                    Texture = tex,
                    Enabled = GUI.enabled,
                });
            }
        }

        static void EmitScrollViewThumbOverlay(ScrollView sv, Rect wb, float opacity)
        {
            var vp = sv.contentViewport;
            var content = sv.contentContainer;
            if (vp == null || content == null) return;
            float vpH = vp.worldBound.height;
            float cH = content.worldBound.height;
            if (!float.IsFinite(vpH) || !float.IsFinite(cH) || cH <= vpH + 2f || vpH <= 16f) return;

            float ratio = Mathf.Clamp01(vpH / cH);
            float thumbH = MathF.Min(vpH, MathF.Max(20f, vpH * ratio));
            float maxScroll = MathF.Max(1f, cH - vpH);
            float frac = Mathf.Clamp01(sv.scrollOffset.y / maxScroll);
            float thumbY = wb.y + frac * (vpH - thumbH);
            var trackRect = new Rect(wb.xMax - 7f, wb.y + 1f, 5f, MathF.Max(0f, vpH - 2f));
            var thumbRect = new Rect(wb.xMax - 7f, thumbY, 5f, thumbH);

            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = EditorGuiStream.NextId(),
                Kind = "rect_fill",
                Rect = trackRect,
                Color = new Color(0.15f, 0.15f, 0.17f, 0.35f * opacity),
                CornerRadii = new Vector4(2.5f, 2.5f, 2.5f, 2.5f),
                Enabled = true,
            });
            EditorGuiStream.Emit(new GuiStreamCommand
            {
                Id = EditorGuiStream.NextId(),
                Kind = "rect_fill",
                Rect = thumbRect,
                Color = new Color(0.55f, 0.57f, 0.62f, 0.65f * opacity),
                CornerRadii = new Vector4(2.5f, 2.5f, 2.5f, 2.5f),
                Enabled = true,
            });
        }

        static Vector4 ExtractCornerRadii(IResolvedStyle rs) => new Vector4(
            SanitizePositive(rs.borderTopLeftRadius),
            SanitizePositive(rs.borderTopRightRadius),
            SanitizePositive(rs.borderBottomRightRadius),
            SanitizePositive(rs.borderBottomLeftRadius));

        static void AttachBorders(GuiStreamCommand cmd, IResolvedStyle rs, float opacity)
        {
            float bt = SanitizePositive(rs.borderTopWidth);
            float br = SanitizePositive(rs.borderRightWidth);
            float bb = SanitizePositive(rs.borderBottomWidth);
            float bl = SanitizePositive(rs.borderLeftWidth);
            if (bt > 0.01f || br > 0.01f || bb > 0.01f || bl > 0.01f)
            {
                var ct = rs.borderTopColor; ct.a *= opacity;
                var cr = rs.borderRightColor; cr.a *= opacity;
                var cb = rs.borderBottomColor; cb.a *= opacity;
                var cl = rs.borderLeftColor; cl.a *= opacity;
                cmd.BorderWidths = new Vector4(bt, br, bb, bl);
                cmd.BorderColors = new[] { ct, cr, cb, cl };
            }
        }

        static float SanitizePositive(float v) => float.IsFinite(v) && v > 0f ? v : 0f;

        static float ReadFloat(JsonObject obj, string key, float fallback) =>
            EditorGuiStream.TryReadFloat(obj[key], out float v) ? v : fallback;

        static int ReadInt(JsonObject obj, string key, int fallback) =>
            EditorGuiStream.TryReadInt(obj[key], out int v) ? v : fallback;
    }
}
