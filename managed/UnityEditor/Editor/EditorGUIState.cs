using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// The editor's IMGUI state and controls. Unbound has no editor windows, so editor GUI runs as in
    /// the batch-mode Editor: the state (indent, change checks, disabled and mixed-value scopes) and
    /// the measurements (property heights) work anywhere; drawing outside OnGUI throws as the
    /// Editor's does (measured, tests/projects/editorui).
    /// </summary>
    public sealed partial class EditorGUI
    {
        static int s_IndentLevel;
        static readonly Stack<bool> s_ChangedStack = new Stack<bool>();
        static readonly Stack<bool> s_EnabledStack = new Stack<bool>();

        /// <summary>The indentation of controls, 15 pixels a level.</summary>
        public static int indentLevel { get => s_IndentLevel; set => s_IndentLevel = value; }

        internal static float indent => s_IndentLevel * 15f;

        public static bool showMixedValue { get; set; }

        public static bool actionKey => Event.current != null && (Application.platform == RuntimePlatform.OSXEditor ? Event.current.command : Event.current.control);

        /// <summary>Starts a block whose controls' changes EndChangeCheck reports.</summary>
        public static void BeginChangeCheck()
        {
            s_ChangedStack.Push(GUI.changed);
            GUI.changed = false;
        }

        /// <summary>Whether a control changed since BeginChangeCheck (GUI.changed); the outer block
        /// sees it changed too. Unbalanced, it reports a change.</summary>
        public static bool EndChangeCheck()
        {
            if (s_ChangedStack.Count == 0)
            {
                GUI.changed = true;
                return true;
            }
            bool changed = GUI.changed;
            GUI.changed |= s_ChangedStack.Pop();
            return changed;
        }

        public static void BeginDisabledGroup(bool disabled) => BeginDisabled(disabled);

        public static void EndDisabledGroup() => EndDisabled();

        public static Rect IndentedRect(Rect source)
        {
            float x = indent;
            return new Rect(source.x + x, source.y, source.width - x, source.height);
        }

        public partial struct DisabledScope : IDisposable
        {
            bool m_Disposed;

            public DisabledScope(bool disabled)
            {
                m_Disposed = false;
                BeginDisabledGroup(disabled);
            }

            public void Dispose()
            {
                if (m_Disposed) return;
                m_Disposed = true;
                EndDisabledGroup();
            }
        }

        public partial class DisabledGroupScope : GUI.Scope
        {
            public DisabledGroupScope(bool disabled) => BeginDisabledGroup(disabled);

            protected override void CloseScope() => EndDisabledGroup();
        }

        public partial class ChangeCheckScope : GUI.Scope
        {
            bool m_ChangeChecked;
            bool m_Changed;

            public ChangeCheckScope() => BeginChangeCheck();

            public bool changed
            {
                get
                {
                    if (!m_ChangeChecked)
                    {
                        m_ChangeChecked = true;
                        m_Changed = EndChangeCheck();
                    }
                    return m_Changed;
                }
            }

            protected override void CloseScope()
            {
                if (!m_ChangeChecked)
                {
                    m_ChangeChecked = true;
                    m_Changed = EndChangeCheck();
                }
            }
        }

        public partial class IndentLevelScope : GUI.Scope
        {
            readonly int m_IndentOffset;

            public IndentLevelScope() : this(1) { }

            public IndentLevelScope(int increment)
            {
                m_IndentOffset = increment;
                indentLevel += increment;
            }

            protected override void CloseScope() => indentLevel -= m_IndentOffset;
        }

        public partial struct MixedValueScope : IDisposable
        {
            bool m_Disposed;
            readonly bool m_Previous;

            public MixedValueScope(bool newShowMixedValue)
            {
                m_Disposed = false;
                m_Previous = showMixedValue;
                showMixedValue = newShowMixedValue;
            }

            void IDisposable.Dispose()
            {
                if (m_Disposed) return;
                m_Disposed = true;
                showMixedValue = m_Previous;
            }
        }

        public partial class PropertyScope : GUI.Scope
        {
            public GUIContent content { get; protected set; }

            public PropertyScope(Rect totalPosition, GUIContent label, SerializedProperty property) =>
                content = BeginProperty(totalPosition, label, property);

            protected override void CloseScope() => EndProperty();
        }

        // ---------------------------------------------------------------- property heights

        public static float GetPropertyHeight(SerializedProperty property) => GetPropertyHeight(property, null, true);

        public static float GetPropertyHeight(SerializedProperty property, bool includeChildren) => GetPropertyHeight(property, null, includeChildren);

        public static float GetPropertyHeight(SerializedProperty property, GUIContent label) => GetPropertyHeight(property, label, true);

        /// <summary>A property's height as the inspector lays it out: its decorators', then its drawer's,
        /// else its own line(s) and, expanded, its children's.</summary>
        public static float GetPropertyHeight(SerializedProperty property, GUIContent label, bool includeChildren) =>
            PropertyHeights.Of(property, label, includeChildren);

        /// <summary>The height a property of a type takes with a label: vectors and rects take one
        /// more line for a label when the view is not wide.</summary>
        public static float GetPropertyHeight(SerializedPropertyType type, GUIContent label) => PropertyHeights.OfType(type, label);

        // ---------------------------------------------------------------- drawing

        static float s_LineHeight = kSingleLineHeight;

        internal static float lineHeight
        {
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            get
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUI.lineHeight");
                    return default;
                }
                return s_LineHeight;
            }
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            set
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUI.lineHeight");
                    return;
                }
                s_LineHeight = value;
            }
        }

        /// <summary>Editor controls draw only in an editor window's OnGUI; outside one the Editor's
        /// throw (its GUI state is not there).</summary>
        internal static void RequireGUI()
        {
            if (Event.current == null) throw new NullReferenceException("Object reference not set to an instance of an object");
        }

        public static bool ToggleLeft(Rect position, string label, bool value) =>
            ToggleLeft(position, GUIContent.Temp(label), value, null);

        public static bool ToggleLeft(Rect position, string label, bool value, GUIStyle labelStyle) =>
            ToggleLeft(position, GUIContent.Temp(label), value, labelStyle);

        public static bool ToggleLeft(Rect position, GUIContent label, bool value) =>
            ToggleLeft(position, label, value, null);

        public static bool ToggleLeft(Rect position, GUIContent label, bool value, GUIStyle labelStyle)
        {
            if (EditorGuiStream.IsRecording)
            {
                RequireGUI();
                return EditorGuiStream.RecordToggle(label, value);
            }
            if (!Compat.InspectorGuiStylesMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUI.ToggleLeft");
                return default;
            }
            RequireGUI();
            return EditorGUIControls.LeftToggle(position, label, value, labelStyle ?? EditorStyles.label);
        }

        public static bool PropertyField(Rect position, SerializedProperty property) => PropertyField(position, property, null, false);
        public static bool PropertyField(Rect position, SerializedProperty property, bool includeChildren) => PropertyField(position, property, null, includeChildren);
        public static bool PropertyField(Rect position, SerializedProperty property, GUIContent label) => PropertyField(position, property, label, false);

        /// <summary>A property's decorators take the top of its rect (unless a drawer of the property
        /// or a PropertyField that shows them itself is drawing it); below them its own drawer draws
        /// it when it has one (the game's), else the Editor's control for its type.</summary>
        public static bool PropertyField(Rect position, SerializedProperty property, GUIContent label, bool includeChildren)
        {
            RequireGUI();
            if (ScriptAttributeUtility.TryGetCachedHandler(property, out var cachedHandler))
                return cachedHandler.OnGUI(position, property, label, includeChildren);
            var drawers = DrawerDispatch.For(property);
            int level = DrawerNesting.LevelFor(property, out bool decorated);
            if (decorated && drawers.Decorators != null)
            {
                float bottom = position.yMax;
                foreach (var decorator in drawers.Decorators)
                {
                    position.height = PropertyHeights.OfDecorator(decorator);
                    // The engine's decorators (a space, a header) have no IMGUI of their own here.
                    if (DrawerNesting.IsGameDrawer(decorator))
                    {
                        float labelWidth = EditorGUIUtility.labelWidth, fieldWidth = EditorGUIUtility.fieldWidth;
                        decorator.OnGUI(position);
                        EditorGUIUtility.labelWidth = labelWidth;
                        EditorGUIUtility.fieldWidth = fieldWidth;
                    }
                    else if (EditorGuiStream.IsRecording)
                    {
                        if (decorator.attribute is HeaderAttribute ha)
                            EditorGuiStream.RecordHeader(ha.header);
                        else if (decorator.attribute is SpaceAttribute sa)
                            EditorGuiStream.RecordSpace(sa.height);
                    }
                    position.y += position.height;
                }
                position.height = bottom - position.y;
            }
            var drawer = drawers.DrawerAt(level);
            if (!DrawerNesting.IsGameDrawer(drawer)) return EditorGUIControls.Property(position, property, label);
            float oldLabelWidth = EditorGUIUtility.labelWidth, oldFieldWidth = EditorGUIUtility.fieldWidth;
            using (DrawerNesting.Enter(property, level))
                drawer.OnGUI(position, property.Copy(), label ?? new GUIContent(property.displayName));
            EditorGUIUtility.labelWidth = oldLabelWidth;
            EditorGUIUtility.fieldWidth = oldFieldWidth;
            return false;
        }
        public static Rect PrefixLabel(Rect totalPosition, GUIContent label)
        {
            if (Compat.InspectorGuiStylesMeasured) return PrefixLabel(totalPosition, 0, label);
            RequireGUI();
            return EditorGUIControls.PrefixLabel(totalPosition, label);
        }

        public static Rect PrefixLabel(Rect totalPosition, GUIContent label, GUIStyle style) => PrefixLabel(totalPosition, 0, label, style);

        internal static GUIStyle DefaultPrefixLabelStyle =>
            Compat.InspectorGuiStylesMeasured ? EditorStyles.label : null;

        public static Rect PrefixLabel(Rect totalPosition, int id, GUIContent label) =>
            PrefixLabel(totalPosition, id, label, DefaultPrefixLabelStyle);

        public static Rect PrefixLabel(Rect totalPosition, int id, GUIContent label, GUIStyle style)
        {
            if (!Compat.InspectorGuiStylesMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUI.PrefixLabel");
                return default;
            }
            // As Unity's: a label for the next control (id 0) waits for that control, also outside
            // OnGUI (tests/projects/editorui EditorGUI.PrefixLabel, windowed Editor).
            if (EditorGUIControls.HasLabelContent(label) && (id != 0 || label == null)) RequireGUI();
            return EditorGUIControls.PrefixLabel(totalPosition, id, label, style);
        }

        public static void HandlePrefixLabel(Rect totalPosition, Rect labelPosition, GUIContent label) =>
            HandlePrefixLabel(totalPosition, labelPosition, label, 0, DefaultPrefixLabelStyle);

        public static void HandlePrefixLabel(Rect totalPosition, Rect labelPosition, GUIContent label, int id) =>
            HandlePrefixLabel(totalPosition, labelPosition, label, id, DefaultPrefixLabelStyle);

        public static void HandlePrefixLabel(Rect totalPosition, Rect labelPosition, GUIContent label, int id, GUIStyle style)
        {
            if (!Compat.InspectorGuiStylesMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUI.HandlePrefixLabel");
                return;
            }
            if (id != 0 || label == null) RequireGUI();
            EditorGUIControls.HandlePrefixLabel(labelPosition, label, id, style);
        }

        public static void DrawRect(Rect rect, Color color)
        {
            RequireGUI();
            if (Event.current.type != EventType.Repaint) return;
            if (EditorGuiStream.IsRecording)
            {
                EditorGuiStream.RecordRectFill(rect, GUI.color * color, default, 0f, null);
                return;
            }
            GuiRender.FillRect(rect, GUI.color * color);
        }

        public static GUIContent BeginProperty(Rect totalPosition, GUIContent label, SerializedProperty property)
        {
            RequireGUI();
            if (!Compat.EditorPropertyScopeMeasured)
            {
                s_PropertyStates.Push(default);
                return label;
            }
            if (property == null)
                throw new NullReferenceException((label == null ? "" : label.text + ": ") + "SerializedProperty is null");

            string tooltip = label?.tooltip;
            s_PropertyContent.text = label == null ? property.displayName : label.text;
            s_PropertyContent.tooltip = string.IsNullOrEmpty(tooltip) ? property.tooltip : tooltip;
            s_PropertyContent.image = label?.image;

            var state = (Enabled: GUI.enabled, Background: GUI.backgroundColor);
            bool previousMixed = showMixedValue;
            int previousDepth = s_PropertyStates.Count;
            s_PropertyStates.Push(state);
            try
            {
                EditorGUIUtility.NotifyBeginProperty(totalPosition, property);
                showMixedValue = property.hasMultipleDifferentValues;
                GUI.enabled = GUI.enabled && property.editable;
                return s_PropertyContent;
            }
            catch
            {
                while (s_PropertyStates.Count > previousDepth) s_PropertyStates.Pop();
                showMixedValue = previousMixed;
                GUI.enabled = state.Enabled;
                GUI.backgroundColor = state.Background;
                throw;
            }
        }

        public static void EndProperty()
        {
            if (!s_PropertyStates.TryPop(out var state) || !Compat.EditorPropertyScopeMeasured) return;
            showMixedValue = false;
            GUI.enabled = state.Enabled;
            GUI.backgroundColor = state.Background;
        }

        static readonly Stack<(bool Enabled, Color Background)> s_PropertyStates = new Stack<(bool, Color)>();
        static readonly GUIContent s_PropertyContent = new GUIContent();
    }

    /// <summary>The auto-layout forms of the editor controls (see <see cref="EditorGUI"/>).</summary>
    public sealed partial class EditorGUILayout
    {
        static readonly GUILayoutOption[] s_PrefixLayoutOptions = { GUILayout.ExpandWidth(false) };

        static Rect Line(GUILayoutOption[] options)
        {
            EditorGUI.RequireGUI();
            return GUILayoutUtility.GetRect(0, EditorGUIUtility.singleLineHeight, options);
        }

        public static bool PropertyField(SerializedProperty property, params GUILayoutOption[] options) => PropertyField(property, null, false, options);
        public static bool PropertyField(SerializedProperty property, GUIContent label, params GUILayoutOption[] options) => PropertyField(property, label, false, options);
        public static bool PropertyField(SerializedProperty property, bool includeChildren, params GUILayoutOption[] options) => PropertyField(property, null, includeChildren, options);

        /// <summary>A property takes a control rect of its height (its drawer's, when it has one)
        /// and is drawn in it. A checkbox without drawers keeps a plain line: the Editor's toggle
        /// rect is not measured.</summary>
        public static bool PropertyField(SerializedProperty property, GUIContent label, bool includeChildren, params GUILayoutOption[] options)
        {
            Rect rect;
            if (property.propertyType == SerializedPropertyType.Boolean && DrawerDispatch.For(property) is { Decorators: null } drawers && drawers.DrawerAt(0) == null)
                rect = Line(options);
            else
                rect = GetControlRect(label == null || label.text != string.Empty || label.image != null, EditorGUI.GetPropertyHeight(property, label, includeChildren), options);
            return EditorGUI.PropertyField(rect, property, label, includeChildren);
        }
        public static Rect GetControlRect(params GUILayoutOption[] options) => GetControlRect(true, options);
        public static Rect GetControlRect(bool hasLabel, params GUILayoutOption[] options) =>
            GetControlRect(hasLabel, EditorGUIUtility.singleLineHeight, options);

        public static Rect GetControlRect(bool hasLabel, float height, params GUILayoutOption[] options)
        {
            EditorGUI.RequireGUI();
            return Compat.EditorControlRectMeasured
                ? ReserveControlRect(hasLabel, height, Compat.EditorControlRectStyle, options)
                : GUILayoutUtility.GetRect(0, height, options);
        }

        public static Rect GetControlRect(bool hasLabel, float height, GUIStyle style, params GUILayoutOption[] options)
        {
            if (!Compat.EditorControlRectMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUILayout.GetControlRect");
                return default;
            }
            EditorGUI.RequireGUI();
            if (style == null && Event.current.type == EventType.Layout) throw new NullReferenceException();
            return ReserveControlRect(hasLabel, height, style, options);
        }

        static Rect ReserveControlRect(bool hasLabel, float height, GUIStyle style, GUILayoutOption[] options)
        {
            float field = EditorGUIUtility.fieldWidth;
            float preferred = EditorGUIUtility.labelWidth + field + Compat.EditorControlLabelGap;
            return GUILayoutUtility.GetRect(hasLabel ? preferred : field, preferred, height, height, style, options);
        }

        static readonly GUILayoutOption[] s_ExpandWidthTrue = { GUILayout.ExpandWidth(true) };
        static readonly GUILayoutOption[] s_ExpandWidthFalse = { GUILayout.ExpandWidth(false) };

        public static void Separator()
        {
            if (EditorGuiStream.IsRecording)
            {
                EditorGUI.RequireGUI();
                EditorGuiStream.RecordSeparator();
                return;
            }
            Space();
        }

        public static void Space() => Space(6f, true);

        public static void Space(float width) => Space(width, true);

        public static void Space(float width, bool expand)
        {
            EditorGUI.RequireGUI();
            if (EditorGuiStream.IsRecording)
            {
                EditorGuiStream.RecordSpace(width);
                return;
            }
            GUILayoutUtility.GetRect(width, width, expand ? s_ExpandWidthTrue : s_ExpandWidthFalse);
        }

        public static Rect BeginHorizontal(params GUILayoutOption[] options) => BeginHorizontal(GUIStyle.none, options);
        public static Rect BeginHorizontal(GUIStyle style, params GUILayoutOption[] options) => BeginHorizontal(GUIContent.none, style, options);
        internal static Rect BeginHorizontal(GUIContent content, GUIStyle style, params GUILayoutOption[] options) =>
            BeginLayoutGroup(content, style, options, vertical: false);

        public static void EndHorizontal() => GUILayout.EndHorizontal();

        public static Rect BeginVertical(params GUILayoutOption[] options) => BeginVertical(GUIStyle.none, options);
        public static Rect BeginVertical(GUIStyle style, params GUILayoutOption[] options) => BeginVertical(GUIContent.none, style, options);
        internal static Rect BeginVertical(GUIContent content, GUIStyle style, params GUILayoutOption[] options) =>
            BeginLayoutGroup(content, style, options, vertical: true);

        static Rect BeginLayoutGroup(GUIContent content, GUIStyle style, GUILayoutOption[] options, bool vertical)
        {
            EditorGUI.RequireGUI();
            return GUILayout.BeginLayoutGroup(content, style, options, vertical, drawContent: false);
        }

        public static void EndVertical() => GUILayout.EndVertical();

        public static void PrefixLabel(string label) => PrefixLabel(GUIContent.Temp(label));

        public static void PrefixLabel(string label, GUIStyle followingStyle) =>
            PrefixLabel(GUIContent.Temp(label), followingStyle);

        public static void PrefixLabel(string label, GUIStyle followingStyle, GUIStyle labelStyle) =>
            PrefixLabel(GUIContent.Temp(label), followingStyle, labelStyle);

        public static void PrefixLabel(GUIContent label) =>
            PrefixLabel(label, Compat.InspectorGuiStylesMeasured && Event.current != null ? (GUIStyle)"Button" : null);

        public static void PrefixLabel(GUIContent label, GUIStyle followingStyle) =>
            PrefixLabel(label, followingStyle, EditorGUI.DefaultPrefixLabelStyle);

        public static void PrefixLabel(GUIContent label, GUIStyle followingStyle, GUIStyle labelStyle)
        {
            if (!Compat.InspectorGuiStylesMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUILayout.PrefixLabel");
                return;
            }
            EditorGUI.RequireGUI();
            bool hasLabel = EditorGUIControls.HasLabelContent(label);
            float prefixWidth = (hasLabel ? EditorGUIUtility.labelWidth : EditorGUI.indent) - followingStyle.margin.left;
            var labelPosition = GUILayoutUtility.GetRect(prefixWidth, EditorGUIUtility.singleLineHeight, followingStyle, s_PrefixLayoutOptions);
            if (!hasLabel) return;
            labelPosition.xMin += EditorGUI.indent;
            EditorGUIControls.HandlePrefixLabel(labelPosition, label, 0, labelStyle);
        }

        public static bool ToggleLeft(string label, bool value, params GUILayoutOption[] options) =>
            ToggleLeft(GUIContent.Temp(label), value, null, options);

        public static bool ToggleLeft(GUIContent label, bool value, params GUILayoutOption[] options) =>
            ToggleLeft(label, value, null, options);

        public static bool ToggleLeft(string label, bool value, GUIStyle labelStyle, params GUILayoutOption[] options) =>
            ToggleLeft(GUIContent.Temp(label), value, labelStyle, options);

        public static bool ToggleLeft(GUIContent label, bool value, GUIStyle labelStyle, params GUILayoutOption[] options)
        {
            if (!Compat.InspectorGuiStylesMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUILayout.ToggleLeft");
                return default;
            }
            return EditorGUI.ToggleLeft(GetControlRect(options), label, value, labelStyle);
        }

        public static bool BeginToggleGroup(string label, bool toggle) => BeginToggleGroup(GUIContent.Temp(label), toggle);

        public static bool BeginToggleGroup(GUIContent label, bool toggle)
        {
            if (EditorGuiStream.IsRecording)
            {
                EditorGUI.RequireGUI();
                toggle = EditorGuiStream.RecordToggle(label, toggle);
                EditorGUI.BeginDisabledGroup(!toggle);
                GUILayout.BeginVertical();
                return toggle;
            }
            if (!Compat.InspectorGuiStylesMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUILayout.BeginToggleGroup");
                return default;
            }

            var labelStyle = EditorStyles.boldLabel;
            var rect = GetControlRect();
            toggle = EditorGUIControls.LeftToggle(rect, label, toggle, labelStyle);
            EditorGUI.BeginDisabledGroup(!toggle);
            GUILayout.BeginVertical();
            return toggle;
        }

        public static void EndToggleGroup()
        {
            if (!Compat.InspectorGuiStylesMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUILayout.EndToggleGroup");
                return;
            }

            GUILayout.EndVertical();
            EditorGUI.EndDisabledGroup();
        }

        public partial class ToggleGroupScope : GUI.Scope
        {
            public bool enabled { get; protected set; }

            public ToggleGroupScope(string label, bool toggle) => enabled = BeginToggleGroup(label, toggle);
            public ToggleGroupScope(GUIContent label, bool toggle) => enabled = BeginToggleGroup(label, toggle);

            protected override void CloseScope() => EndToggleGroup();
        }

        public partial class HorizontalScope : GUI.Scope
        {
            public Rect rect { get; protected set; }
            public HorizontalScope(params GUILayoutOption[] options) => rect = BeginHorizontal(options);
            public HorizontalScope(GUIStyle style, params GUILayoutOption[] options) => rect = BeginHorizontal(style, options);
            internal HorizontalScope(GUIContent content, GUIStyle style, params GUILayoutOption[] options) =>
                rect = BeginHorizontal(content, style, options);
            protected override void CloseScope() => EndHorizontal();
        }

        public partial class VerticalScope : GUI.Scope
        {
            public Rect rect { get; protected set; }
            public VerticalScope(params GUILayoutOption[] options) => rect = BeginVertical(options);
            public VerticalScope(GUIStyle style, params GUILayoutOption[] options) => rect = BeginVertical(style, options);
            internal VerticalScope(GUIContent content, GUIStyle style, params GUILayoutOption[] options) =>
                rect = BeginVertical(content, style, options);
            protected override void CloseScope() => EndVertical();
        }

    }

    /// <summary>What the editor controls do inside an OnGUI (a game's, under UNITY_EDITOR): IMGUI's
    /// own controls with the editor's label column.</summary>
    internal static class EditorGUIControls
    {
        // Space between a prefix label and its field in tests/projects/editortogglegroup.
        const float PrefixLabelGap = 2f;
        static readonly int s_ToggleHash = "s_ToggleHash".GetHashCode();
        static GUIStyle s_MixedLeftToggle;
        static GUIContent s_PendingPrefixContent;
        static GUIStyle s_PendingPrefixStyle;
        static Rect s_PendingPrefixRect;
        static Color s_PendingPrefixColor;
        static bool s_HasPendingPrefix;

        internal static bool HasLabelContent(GUIContent label) =>
            label == null || label.text != string.Empty || label.image != null;

        internal static Rect PrefixLabel(Rect position, GUIContent label)
        {
            var indented = EditorGUI.IndentedRect(position);
            float width = EditorGUIUtility.labelWidth - EditorGUI.indent;
            GUI.Label(new Rect(indented.x, indented.y, width, indented.height), label);
            return new Rect(indented.x + width, indented.y, indented.width - width, indented.height);
        }

        internal static Rect PrefixLabel(Rect position, int id, GUIContent label, GUIStyle style)
        {
            var indented = EditorGUI.IndentedRect(position);
            if (!HasLabelContent(label)) return indented;

            float labelWidth = EditorGUIUtility.labelWidth;
            var labelPosition = new Rect(indented.x, position.y, labelWidth - EditorGUI.indent, EditorGUIUtility.singleLineHeight);
            HandlePrefixLabel(labelPosition, label, id, style);
            float fieldOffset = labelWidth + PrefixLabelGap;
            return new Rect(position.x + fieldOffset, position.y, position.width - fieldOffset, position.height);
        }

        internal static void HandlePrefixLabel(Rect labelPosition, GUIContent label, int id, GUIStyle style)
        {
            if (id != 0 || label == null)
            {
                DrawPrefixLabel(labelPosition, label, id, style);
                return;
            }
            s_PendingPrefixContent ??= new GUIContent();
            s_PendingPrefixContent.text = label.text;
            s_PendingPrefixContent.image = label.image;
            s_PendingPrefixContent.tooltip = label.tooltip;
            s_PendingPrefixStyle = style;
            s_PendingPrefixRect = labelPosition;
            s_PendingPrefixColor = GUI.color;
            s_HasPendingPrefix = true;
        }

        internal static void CompletePendingPrefixLabel(int id)
        {
            if (!s_HasPendingPrefix) return;
            if (Event.current == null)
            {
                // Outside OnGUI the label cannot be drawn: as in the Editor, each control id taken
                // then logs the NullReferenceException, the label stays pending and GUI.color keeps
                // the label's (tests/projects/editorui Handles.PositionHandle, Handles.Button).
                if (string.IsNullOrEmpty(s_PendingPrefixContent.text)) { s_HasPendingPrefix = false; return; }
                GUI.color = s_PendingPrefixColor;
                Debug.LogException(new NullReferenceException("Object reference not set to an instance of an object"));
                return;
            }
            var style = s_PendingPrefixStyle;
            s_HasPendingPrefix = false;
            s_PendingPrefixStyle = null;
            var label = s_PendingPrefixContent;
            var previous = GUI.color;
            try
            {
                if (!string.IsNullOrEmpty(label.text))
                {
                    GUI.color = s_PendingPrefixColor;
                    DrawPrefixLabel(s_PendingPrefixRect, label, id, style);
                }
            }
            finally
            {
                GUI.color = previous;
                label.text = null;
                label.image = null;
                label.tooltip = null;
            }
        }

        internal static void Label(Rect position, GUIContent label) => GUI.Label(EditorGUI.IndentedRect(position), label);

        internal static bool LeftToggle(Rect position, GUIContent label, bool value, GUIStyle labelStyle)
        {
            var current = Event.current;
            var type = current.type;
            int id = GUIUtility.GetControlID(s_ToggleHash, FocusType.Keyboard, position);
            var toggleStyle = EditorStyles.toggle;
            var togglePosition = EditorGUI.IndentedRect(position);
            var labelPosition = togglePosition;
            labelPosition.xMin += toggleStyle.padding.left;
            labelPosition.y -= (toggleStyle.margin.top - toggleStyle.margin.bottom) / 2;

            if (label != null) DrawPrefixLabel(labelPosition, label, id, labelStyle);

            if (EditorGUI.showMixedValue)
            {
                value = false;
                toggleStyle = s_MixedLeftToggle ??= new GUIStyle { name = InspectorTogglePaint.MixedStyleName };
            }
            if (type == EventType.MouseDown && current.button != 0) return value;
            bool selected = GUI.DoToggle(togglePosition, id, value, GUIContent.none, toggleStyle);
            if (current.type != type) GUIUtility.keyboardControl = id;
            return selected;
        }

        static void DrawPrefixLabel(Rect position, GUIContent label, int id, GUIStyle style)
        {
            var current = Event.current;
            if (current.type == EventType.Repaint)
            {
                position.width = Mathf.Max(1f, position.width);
                Color previous = GUI.backgroundColor;
                GUI.backgroundColor = Color.white;
                try { style.DrawPrefixLabel(position, label, id); }
                finally { GUI.backgroundColor = previous; }
            }
            else if (current.type == EventType.MouseDown && current.button == 0 && GUI.enabled &&
                position.Contains(current.mousePosition))
            {
                if (GUIUtility.CanHaveKeyboardFocus(id)) GUIUtility.keyboardControl = id;
                EditorGUIUtility.editingTextField = false;
            }
        }

        internal static bool Property(Rect position, SerializedProperty property, GUIContent label)
        {
            label = EditorGUI.BeginProperty(position, label, property);
            try
            {
                label ??= new GUIContent(property.displayName);
                switch (property.propertyType)
                {
                    case SerializedPropertyType.Integer: property.intValue = EditorGUI.IntField(position, label, property.intValue); break;
                    case SerializedPropertyType.Float: property.floatValue = EditorGUI.FloatField(position, label, property.floatValue); break;
                    case SerializedPropertyType.Boolean:
                    {
                        // Unity's DefaultPropertyField.
                        EditorGUI.BeginChangeCheck();
                        bool newValue = EditorGUI.Toggle(position, label, property.boolValue);
                        if (EditorGUI.EndChangeCheck()) property.boolValue = newValue;
                        break;
                    }
                    case SerializedPropertyType.String: property.stringValue = EditorGUI.TextField(position, label, property.stringValue); break;
                    default:
                        if (EditorGUI.DefaultPickerPropertyField(position, property, label)) break;
                        // Unity's DefaultPropertyField: a foldout that also toggles on its label.
                        if (property.hasVisibleChildren)
                            property.isExpanded = EditorGUI.Unmeasured("UnityEditor.EditorGUI.Foldout")
                                ? property.isExpanded
                                : EditorGUI.Foldout(position, property.isExpanded, label, true, EditorStyles.foldout);
                        else Label(position, label);
                        break;
                }
                return property.isExpanded;
            }
            finally { EditorGUI.EndProperty(); }
        }
    }

    /// <summary>Property heights as the inspector computes them (measured in tests/projects/editorui).</summary>
    internal static class PropertyHeights
    {
        const float Line = 18f;
        // The theme's multi-field row spacing (EditorGUI's multi fields draw with it too).
        internal const float Spacing = 2f;

        static bool HasContent(GUIContent label) => label == null || !string.IsNullOrEmpty(label.text) || label.image != null;

        internal static float OfType(SerializedPropertyType type, GUIContent label)
        {
            float labelLine = HasContent(label) && !EditorGUIUtility.wideMode ? Line + Spacing : 0f;
            // A bounds field keeps its label on its own line in wide mode too (Unity's C#; measured:
            // tests/projects/editormultifields layout/repaint/wideRects).
            if (type == SerializedPropertyType.Bounds || type == SerializedPropertyType.BoundsInt)
                return (HasContent(label) ? Line + Spacing : 0f) + Line * 2 + Spacing;
            switch (type)
            {
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Quaternion:
                case SerializedPropertyType.Vector2Int:
                case SerializedPropertyType.Vector3Int:
                    return labelLine + Line;
                case SerializedPropertyType.Rect:
                case SerializedPropertyType.RectInt:
                    return labelLine + Line * 2 + Spacing;
                default:
                    return Line;
            }
        }

        // A property's drawers are the ones PropertyField finds (DrawerDispatch: the declaring field,
        // a collection's attributes on its elements, the built-in attributes); the engine's own
        // drawers and decorators are measured here, a game's by its GetHeight/GetPropertyHeight.
        const float TextAreaLine = 15f;

        // The label's line, the first text line and 15 points for each further one: the lines are
        // the height the text has in the Editor's text area style at the context's width, in
        // steps of 15 points, within the attribute's limits. A text that wraps at that width
        // takes its wrapped lines, and the style's padding makes a text exactly n lines high
        // count n + 1 (tests/projects/editorskin textArea/group*, tests/projects/imguicontainer
        // builtin.heights longNote). The style is the Editor's: there is none before a GUI pass.
        static float OfTextArea(SerializedProperty property, TextAreaAttribute area)
        {
            if (!EditorStyles.Available) EditorStyles.Require();
            string text = property.propertyType == SerializedPropertyType.String ? property.stringValue : "";
            float textHeight = EditorStyles.TextAreaStyle.CalcHeight(GUIContent.Temp(text ?? ""), EditorGUIUtility.contextWidth);
            int lines = Mathf.Clamp(Mathf.CeilToInt(textHeight / TextAreaLine), area.minLines, area.maxLines);
            return Line + Line + (lines - 1) * TextAreaLine;
        }

        internal static float OfDecorator(DecoratorDrawer decorator)
        {
            switch (decorator)
            {
                case SpaceDrawer _:
                    return ((SpaceAttribute)decorator.attribute).height;
                case HeaderDrawer _:
                    // A line and a half, and the bold label's line height for each further line of
                    // the header. The style is the Editor's: there is none before a GUI pass.
                    if (!EditorStyles.Available) EditorStyles.Require();
                    string header = ((HeaderAttribute)decorator.attribute).header;
                    int lines = 1;
                    if (header != null)
                        foreach (char c in header)
                            if (c == '\n') lines++;
                    return lines == 1 ? Line * 1.5f : Line * 1.5f + EditorStyles.boldLabel.CalcHeight(new GUIContent(header), 1f) / lines * (lines - 1);
                default:
                    return decorator.GetHeight();
            }
        }

        internal static float Of(SerializedProperty property, GUIContent label, bool includeChildren)
        {
            if (ScriptAttributeUtility.TryGetCachedHandler(property, out var cachedHandler))
                return cachedHandler.GetHeight(property, label, includeChildren);
            var drawers = DrawerDispatch.For(property);
            float height = 0f;
            // A drawer measuring its own property again gets the next drawer, without the
            // decorators; so does a PropertyField that shows the decorators itself.
            int level = DrawerNesting.LevelFor(property, out bool decorated);
            if (drawers.Decorators != null && decorated)
            {
                foreach (var decorator in drawers.Decorators) height += OfDecorator(decorator);
            }
            var drawer = drawers.DrawerAt(level);
            if (DrawerNesting.IsGameDrawer(drawer))
            {
                using (DrawerNesting.Enter(property, level))
                    return height + drawer.GetPropertyHeight(property.Copy(), label ?? new GUIContent(property.displayName));
            }
            return height + OfBuiltIn(property, drawer, label, includeChildren);
        }

        internal static float OfBuiltIn(SerializedProperty property, PropertyDrawer drawer, GUIContent label, bool includeChildren)
        {
            switch (drawer?.attribute)
            {
                case MultilineAttribute multiline:
                    return (!EditorGUIUtility.wideMode ? Line : 0f) + Line + (multiline.lines - 1) * 13f;
                case TextAreaAttribute area:
                    return OfTextArea(property, area);
            }
            return OfProperty(property, label, includeChildren);
        }

        static float OfProperty(SerializedProperty property, GUIContent label, bool includeChildren)
        {
            if (property.isArray && property.propertyType != SerializedPropertyType.String)
            {
                if (!includeChildren || !property.isExpanded) return Line;
                // A reorderable list: header, elements (or the empty line), footer.
                int count = property.arraySize;
                if (count == 0) return 48f + 21f;
                float h = 48f;
                for (int i = 0; i < count; i++) h += EditorGUI.GetPropertyHeight(property.GetArrayElementAtIndex(i)) + Spacing;
                return h;
            }
            float single = OfType(property.propertyType, label);
            if (!includeChildren || !property.isExpanded || property.propertyType != SerializedPropertyType.Generic || !property.hasVisibleChildren) return single;
            float total = single;
            var child = property.Copy();
            var end = property.GetEndProperty();
            if (child.NextVisible(true))
            {
                do
                {
                    if (SerializedProperty.EqualContents(child, end)) break;
                    total += EditorGUI.GetPropertyHeight(child, null, true) + Spacing;
                }
                while (child.NextVisible(false));
            }
            return total;
        }
    }

    public abstract partial class GUIDrawer
    {
        protected GUIDrawer() { }
    }

    public abstract partial class PropertyDrawer : GUIDrawer
    {
        internal PropertyAttribute m_Attribute;
        internal FieldInfo m_FieldInfo;
        internal string m_PreferredLabel;

        protected PropertyDrawer() { }

        public PropertyAttribute attribute => m_Attribute;

        public FieldInfo fieldInfo => m_FieldInfo;

        public string preferredLabel => m_PreferredLabel;

        public virtual void OnGUI(Rect position, SerializedProperty property, GUIContent label) => EditorGUI.PropertyField(position, property, label);

        public virtual float GetPropertyHeight(SerializedProperty property, GUIContent label) => EditorGUI.GetPropertyHeight(property.propertyType, label);

        [Obsolete("CanCacheInspectorGUI has been deprecated and is no longer used.", false)]
        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        public virtual bool CanCacheInspectorGUI(SerializedProperty property)
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PropertyDrawer.CanCacheInspectorGUI");
                return default;
            }
            return true;
        }
    }

    public abstract partial class DecoratorDrawer : GUIDrawer
    {
        internal PropertyAttribute m_Attribute;

        protected DecoratorDrawer() { }

        public PropertyAttribute attribute => m_Attribute;

        [Unbound.EditorFaithful("Unity's base implementation")]
        public virtual void OnGUI(Rect position) { }

        public virtual float GetHeight() => EditorGUIUtility.singleLineHeight;

        [Obsolete("CanCacheInspectorGUI has been deprecated and is no longer used.", false)]
        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        public virtual bool CanCacheInspectorGUI()
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.DecoratorDrawer.CanCacheInspectorGUI");
                return default;
            }
            return true;
        }
    }

    [global::System.@AttributeUsageAttribute(global::System.AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
    public sealed partial class CustomPropertyDrawer : Attribute
    {
        internal Type m_Type;
        internal bool m_UseForChildren;

        public CustomPropertyDrawer(Type type) => m_Type = type;

        public CustomPropertyDrawer(Type type, bool useForChildren)
        {
            m_Type = type;
            m_UseForChildren = useForChildren;
        }
    }

    public partial class SerializedProperty
    {
        /// <summary>The script field the property's node was read from (drawers look at its
        /// attributes and type).</summary>
        internal FieldInfo UnboundField => SerializedTree.FieldOf(N);

        /// <summary>The script field that declares the property; for an array or list element, the
        /// collection's field.</summary>
        internal FieldInfo UnboundDeclaringField => SerializedTree.DeclaringFieldOf(N);
    }

    /// <summary>The Editor's control styles. Supported Inspector styles are available during
    /// Game view OnGUI. The other window styles retain the batch-mode exception measured in
    /// tests/projects/editorui.</summary>
    public sealed partial class EditorStyles
    {
        static GUIStyle s_LightLabel;
        static GUIStyle s_DarkLabel;
        static GUIStyle s_LightBoldLabel;
        static GUIStyle s_DarkBoldLabel;
        static GUIStyle s_LightToggle;
        static GUIStyle s_DarkToggle;
        static GUIStyle s_LightPopup;
        static GUIStyle s_DarkPopup;
        static GUIStyle s_LightHelpBox;
        static GUIStyle s_DarkHelpBox;

        /// <summary>Whether the styles are there: in the interactive Editor Unbound plays as, the
        /// Editor's windows have made them before any game code runs, so also outside a GUI pass
        /// (the windowed Editor: tests/projects/editorui EditorStyles.*, editorvaluefields and
        /// editormultifields outside/*).</summary>
        internal static bool HasInspectorStyles => Compat.InspectorGuiStylesMeasured;

        internal static bool Available => HasInspectorStyles;

        static GUIStyle s_InspectorHorizontalDefaultMargins;
        static GUIStyle s_InspectorDefaultMargins;

        /// <summary>The inspector's horizontal margins: 18 points left, 4 right.</summary>
        internal static GUIStyle inspectorHorizontalDefaultMargins => s_InspectorHorizontalDefaultMargins ??= new GUIStyle { padding = new RectOffset(18, 4, 0, 0) };

        internal static void Require() => throw new NullReferenceException("Object reference not set to an instance of an object");

        static GUIStyle Style() { Require(); return null; }

        public static GUIStyle label
        {
            get
            {
                if (!HasInspectorStyles) return Style();
                return EditorGUIUtility.isProSkin
                    ? s_DarkLabel ??= CreateInspectorLabel(dark: true, bold: false)
                    : s_LightLabel ??= CreateInspectorLabel(dark: false, bold: false);
            }
        }
        public static GUIStyle miniLabel => SkinStyle("MiniLabel");
        public static GUIStyle largeLabel => SkinStyle("LargeLabel");
        public static GUIStyle boldLabel
        {
            get
            {
                if (!HasInspectorStyles) return Style();
                return EditorGUIUtility.isProSkin
                    ? s_DarkBoldLabel ??= CreateInspectorLabel(dark: true, bold: true)
                    : s_LightBoldLabel ??= CreateInspectorLabel(dark: false, bold: true);
            }
        }
        public static GUIStyle miniBoldLabel => SkinStyle("MiniBoldLabel");
        static GUIStyle s_CenteredGreyMiniLabel;
        static GUIStyle s_CenteredGreyMiniLabelSource;

        /// <summary>Unity's: the mini label centred, grey in every state but onNormal.</summary>
        public static GUIStyle centeredGreyMiniLabel
        {
            get
            {
                var source = miniLabel;
                if (s_CenteredGreyMiniLabel == null || s_CenteredGreyMiniLabelSource != source)
                {
                    s_CenteredGreyMiniLabelSource = source;
                    s_CenteredGreyMiniLabel = new GUIStyle(source)
                    {
                        alignment = TextAnchor.MiddleCenter,
                        normal = { textColor = Color.grey },
                        hover = { textColor = Color.grey },
                        active = { textColor = Color.grey },
                        focused = { textColor = Color.grey },
                    };
                }
                return s_CenteredGreyMiniLabel;
            }
        }
        public static GUIStyle wordWrappedMiniLabel => SkinStyle("WordWrappedMiniLabel");
        public static GUIStyle wordWrappedLabel => SkinStyle("WordWrappedLabel");
        public static GUIStyle linkLabel => SkinStyle("LinkLabel");
        public static GUIStyle whiteLabel => SkinStyle("WhiteLabel");
        public static GUIStyle textField => HasInspectorStyles ? TextFieldStyle : Style();
        public static GUIStyle textArea => HasInspectorStyles ? TextAreaStyle : Style();
        public static GUIStyle numberField => HasInspectorStyles ? TextFieldStyle : Style();

        static GUIStyle s_TextArea;
        static GUIStyle s_TextAreaSource;

        /// <summary>The text field style of the Editor's skin (number fields have the same one).</summary>
        internal static GUIStyle TextFieldStyle => Unbound.Runtime.EditorGuiSkins.Current.textField;

        /// <summary>The text field style with word wrap.</summary>
        internal static GUIStyle TextAreaStyle
        {
            get
            {
                var source = TextFieldStyle;
                if (s_TextArea == null || s_TextAreaSource != source)
                {
                    s_TextAreaSource = source;
                    s_TextArea = new GUIStyle(source) { wordWrap = true };
                }
                return s_TextArea;
            }
        }
        public static GUIStyle popup
        {
            get
            {
                if (!HasInspectorStyles) return Style();
                return EditorGUIUtility.isProSkin
                    ? s_DarkPopup ??= CreatePopup(dark: true)
                    : s_LightPopup ??= CreatePopup(dark: false);
            }
        }
        public static GUIStyle objectField => SkinStyle("ObjectField");
        public static GUIStyle objectFieldThumb => SkinStyle("ObjectFieldThumb");
        public static GUIStyle objectFieldMiniThumb => SkinStyle("ObjectFieldMiniThumb");
        internal static GUIStyle objectFieldButton => SkinStyle("ObjectFieldButton");
        public static GUIStyle colorField => SkinStyle("ColorField");
        internal static GUIStyle colorPickerBox => SkinStyle("ColorPickerBox");
        /// <summary>The layer mask field's style is the popup's (the same style).</summary>
        public static GUIStyle layerMaskField => popup;

        static readonly System.Collections.Generic.Dictionary<string, GUIStyle> s_SkinStyles = new System.Collections.Generic.Dictionary<string, GUIStyle>();
        static GUISkin s_SkinStylesSkin;

        /// <summary>A style of the Editor's skin by name, as the Editor's EditorStyles take it
        /// (the game skin has none of these): one instance per skin.</summary>
        static GUIStyle SkinStyle(string name)
        {
            if (!HasInspectorStyles) return Style();
            var skin = Unbound.Runtime.EditorGuiSkins.Current;
            if (s_SkinStylesSkin != skin)
            {
                s_SkinStyles.Clear();
                s_SkinStylesSkin = skin;
            }
            if (s_SkinStyles.TryGetValue(name, out var style)) return style;
            style = skin.FindStyle(name);
            if (style == null)
            {
                Debug.LogError("Missing built-in guistyle " + name);
                style = GUISkin.error;
            }
            s_SkinStyles[name] = style;
            return style;
        }
        public static GUIStyle toggle
        {
            get
            {
                if (!HasInspectorStyles) return Style();
                return EditorGUIUtility.isProSkin
                    ? s_DarkToggle ??= CreateToggle(dark: true)
                    : s_LightToggle ??= CreateToggle(dark: false);
            }
        }
        /// <summary>For tests, whose host has no skin images: the toggle style both themes give
        /// (null restores the skin's).</summary>
        internal static void SetToggleForTests(GUIStyle style) => s_DarkToggle = s_LightToggle = style;

        /// <summary>For tests, whose host has no skin images: the helpBox style both themes give
        /// (null restores the skin's).</summary>
        internal static void SetHelpBoxForTests(GUIStyle style) => s_DarkHelpBox = s_LightHelpBox = style;
        public static GUIStyle radioButton => SkinStyle("Radio");
        internal static GUIStyle minMaxHorizontalSliderThumb => SkinStyle("MinMaxHorizontalSliderThumb");
        public static GUIStyle foldout => SkinStyle("Foldout");
        public static GUIStyle foldoutHeader => SkinStyle("FoldoutHeader");
        public static GUIStyle helpBox
        {
            get
            {
                if (!HasInspectorStyles) return Style();
                return EditorGUIUtility.isProSkin
                    ? s_DarkHelpBox ??= CreateHelpBox(dark: true)
                    : s_LightHelpBox ??= CreateHelpBox(dark: false);
            }
        }
        public static GUIStyle toolbar => SkinStyle("toolbar");
        public static GUIStyle toolbarButton => SkinStyle("toolbarbutton");
        public static GUIStyle toolbarDropDown => SkinStyle("toolbarDropDown");
        public static GUIStyle toolbarSearchField => SkinStyle("ToolbarSearchTextField");
        // Unity's EditorStyles members that are the Editor skin's style of that name.
        public static GUIStyle whiteMiniLabel => SkinStyle("WhiteMiniLabel");
        public static GUIStyle whiteLargeLabel => SkinStyle("WhiteLargeLabel");
        public static GUIStyle whiteBoldLabel => SkinStyle("WhiteBoldLabel");
        public static GUIStyle miniButtonMid => SkinStyle("miniButtonMid");
        public static GUIStyle miniButtonRight => SkinStyle("miniButtonRight");
        public static GUIStyle miniPullDown => SkinStyle("MiniPullDown");
        internal static GUIStyle boldTextField => SkinStyle("BoldTextFIeld");
        internal static GUIStyle toggleMixed => SkinStyle("ToggleMixed");
        internal static GUIStyle titlebarFoldout => SkinStyle("Titlebar Foldout");
        public static GUIStyle foldoutPreDrop => SkinStyle("FoldoutPreDrop");
        public static GUIStyle foldoutHeaderIcon => SkinStyle("FoldoutHeaderIcon");
        internal static GUIStyle optionsButtonStyle => SkinStyle("PaneOptions");
        internal static GUIStyle textFieldDropDown => SkinStyle("TextFieldDropDown");
        internal static GUIStyle textFieldDropDownText => SkinStyle("TextFieldDropDownText");
        internal static GUIStyle overrideMargin => SkinStyle("OverrideMargin");
        internal static GUIStyle contentToolbar => SkinStyle("contentToolbar");
        internal static GUIStyle toolbarButtonLeft => SkinStyle("toolbarbuttonLeft");
        internal static GUIStyle toolbarButtonRight => SkinStyle("toolbarbuttonRight");
        public static GUIStyle toolbarPopup => SkinStyle("toolbarPopup");
        internal static GUIStyle toolbarPopupLeft => SkinStyle("toolbarPopupLeft");
        internal static GUIStyle toolbarPopupRight => SkinStyle("toolbarPopupRight");
        internal static GUIStyle toolbarDropDownLeft => SkinStyle("toolbarDropDownLeft");
        internal static GUIStyle toolbarDropDownRight => SkinStyle("toolbarDropDownRight");
        internal static GUIStyle toolbarDropDownToggle => SkinStyle("toolbarDropDownToggle");
        internal static GUIStyle toolbarDropDownToggleButton => SkinStyle("ToolbarDropDownToggleButton");
        internal static GUIStyle toolbarDropDownToggleRight => SkinStyle("toolbarDropDownToggleRight");
        internal static GUIStyle toolbarCreateAddNewDropDown => SkinStyle("ToolbarCreateAddNewDropDown");
        public static GUIStyle toolbarTextField => SkinStyle("toolbarTextField");
        internal static GUIStyle toolbarLabel => SkinStyle("ToolbarLabel");
        internal static GUIStyle toolbarSearchFieldPopup => SkinStyle("ToolbarSearchTextFieldPopup");
        internal static GUIStyle toolbarSearchFieldWithJumpSynced => SkinStyle("ToolbarSearchTextFieldWithJumpSynced");
        internal static GUIStyle toolbarSearchFieldWithJumpPopupSynced => SkinStyle("ToolbarSearchTextFieldWithJumpPopupSynced");
        internal static GUIStyle toolbarSearchFieldWithJump => SkinStyle("ToolbarSearchTextFieldWithJump");
        internal static GUIStyle toolbarSearchFieldWithJumpPopup => SkinStyle("ToolbarSearchTextFieldWithJumpPopup");
        internal static GUIStyle toolbarSearchFieldJumpButton => SkinStyle("ToolbarSearchTextFieldJumpButton");
        internal static GUIStyle toolbarSearchFieldCancelButton => SkinStyle("ToolbarSearchCancelButton");
        internal static GUIStyle toolbarSearchFieldCancelButtonEmpty => SkinStyle("ToolbarSearchCancelButtonEmpty");
        internal static GUIStyle toolbarSearchFieldCancelButtonWithJump => SkinStyle("ToolbarSearchCancelButtonWithJump");
        internal static GUIStyle toolbarSearchFieldCancelButtonWithJumpEmpty => SkinStyle("ToolbarSearchCancelButtonWithJumpEmpty");
        internal static GUIStyle viewBackground => SkinStyle("TabWindowBackground");
        internal static GUIStyle inspectorBig => SkinStyle("In BigTitle");
        internal static GUIStyle inspectorTitlebar => SkinStyle("IN Title");
        internal static GUIStyle inspectorTitlebarFlat => SkinStyle("IN Title Flat");
        internal static GUIStyle inspectorTitlebarText => SkinStyle("IN TitleText");
        public static GUIStyle iconButton => SkinStyle("IconButton");
        internal static GUIStyle tooltip => SkinStyle("Tooltip");
        internal static GUIStyle notificationText => SkinStyle("NotificationText");
        internal static GUIStyle notificationBackground => SkinStyle("NotificationBackground");
        internal static GUIStyle assetLabel => SkinStyle("AssetLabel");
        internal static GUIStyle assetLabelPartial => SkinStyle("AssetLabel Partial");
        internal static GUIStyle assetLabelIcon => SkinStyle("AssetLabel Icon");
        internal static GUIStyle searchField => SkinStyle("SearchTextField");
        internal static GUIStyle searchFieldCancelButton => SkinStyle("SearchCancelButton");
        internal static GUIStyle searchFieldCancelButtonEmpty => SkinStyle("SearchCancelButtonEmpty");
        internal static GUIStyle toolbarSlider => SkinStyle("ToolbarSlider");
        internal static GUIStyle dropDownList => SkinStyle("DropDownButton");
        internal static GUIStyle dropDownToggleButton => SkinStyle("DropDownToggleButton");
        internal static GUIStyle minMaxStateDropdown => SkinStyle("IN MinMaxStateDropdown");
        internal static GUIStyle progressBarBack => SkinStyle("ProgressBarBack");
        internal static GUIStyle progressBarBar => SkinStyle("ProgressBarBar");
        internal static GUIStyle progressBarText => SkinStyle("ProgressBarText");
        internal static GUIStyle scrollViewAlt => SkinStyle("ScrollViewAlt");
        public static GUIStyle miniButton => SkinStyle("miniButton");
        public static GUIStyle miniButtonLeft => SkinStyle("miniButtonLeft");
        public static GUIStyle selectionRect => SkinStyle("selectionRect");
        /// <summary>The inspector's margins: 18 points left, 4 right, 4 at the top.</summary>
        public static GUIStyle inspectorDefaultMargins =>
            HasInspectorStyles ? s_InspectorDefaultMargins ??= new GUIStyle { padding = new RectOffset(18, 4, 4, 0) } : Style();
        static GUIStyle s_InspectorFullWidthMargins;

        /// <summary>Unity's full-width margins: the right padding on both sides, one more on the left.</summary>
        public static GUIStyle inspectorFullWidthMargins =>
            HasInspectorStyles ? s_InspectorFullWidthMargins ??= new GUIStyle { padding = new RectOffset(5, 4, 0, 0) } : Style();

        /// <summary>The Editor's UI font (its fonts load without a window).</summary>
        public static Font standardFont => EditorFonts.Standard;

        public static Font boldFont
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.boldFont");
                    return default;
                }
                return EditorFonts.Bold;
            }
        }

        public static Font miniFont
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.miniFont");
                    return default;
                }
                return EditorFonts.Mini;
            }
        }

        public static Font miniBoldFont
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.miniBoldFont");
                    return default;
                }
                return EditorFonts.Bold;
            }
        }

        [Obsolete("structHeadingLabel is deprecated, use EditorStyles.label instead.")]
        public static GUIStyle structHeadingLabel
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.structHeadingLabel");
                    return default;
                }
                return label;
            }
        }

        public static GUIStyle miniTextField
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.miniTextField");
                    return default;
                }
                return SkinStyle("MiniTextField");
            }
        }

        public static GUIStyle toggleGroup
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.toggleGroup");
                    return default;
                }
                return SkinStyle("BoldToggle");
            }
        }

        internal static GUIStyle frameBox
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.frameBox");
                    return default;
                }
                return SkinStyle("FrameBox");
            }
        }

        internal static GUIStyle foldoutSelected
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.foldoutSelected");
                    return default;
                }
                return HasInspectorStyles ? GUIStyle.none : Style();
            }
        }

        static GUIStyle s_HelpBoxLabel;

        internal static GUIStyle helpBoxLabel
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.helpBoxLabel");
                    return default;
                }
                var source = helpBox;
                if (s_HelpBoxLabel == null)
                    s_HelpBoxLabel = new GUIStyle(source);
                else
                    s_HelpBoxLabel.CopyFrom(source);
                s_HelpBoxLabel.name = "HelpBoxLabel";
                s_HelpBoxLabel.normal.background = null;
                s_HelpBoxLabel.hover.background = null;
                s_HelpBoxLabel.active.background = null;
                s_HelpBoxLabel.focused.background = null;
                s_HelpBoxLabel.onNormal.background = null;
                s_HelpBoxLabel.onHover.background = null;
                s_HelpBoxLabel.onActive.background = null;
                s_HelpBoxLabel.onFocused.background = null;
                return s_HelpBoxLabel;
            }
        }

        internal static Vector2 knobSize
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.knobSize");
                    return default;
                }
                if (!HasInspectorStyles) Require();
                return new Vector2(40f, 40f);
            }
        }

        internal static Vector2 miniKnobSize
        {
            [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
            get
            {
                if (!Compat.EditorGuiRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorStyles.miniKnobSize");
                    return default;
                }
                if (!HasInspectorStyles) Require();
                return new Vector2(29f, 29f);
            }
        }

        static GUIStyle CreateInspectorLabel(bool dark, bool bold)
        {
            // Resolved Inspector theme values from tests/projects/editorstyles. The style uses
            // the current GUI skin font unless the caller assigns a font explicitly.
            var text = dark ? new Color32(196, 196, 196, 255) : new Color32(9, 9, 9, 255);
            var focus = dark ? new Color32(129, 180, 255, 255) : new Color32(0, 60, 136, 255);
            var style = new GUIStyle
            {
                name = bold ? "BoldLabel" : "ControlLabel",
                fontSize = 12,
                fontStyle = bold ? FontStyle.Bold : FontStyle.Normal,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                imagePosition = ImagePosition.ImageLeft,
                padding = new RectOffset(1, 1, 0, 0),
                margin = new RectOffset(3, 3, 2, 2),
                richText = false,
            };
            style.normal.textColor = style.hover.textColor = style.onHover.textColor = text;
            style.focused.textColor = focus;
            style.onFocused.textColor = Color.white;
            if (bold)
            {
                style.active.textColor = style.onActive.textColor = text;
                style.onNormal.textColor = dark ? new Color32(210, 210, 210, 255) : new Color32(0, 0, 0, 255);
            }
            else
            {
                style.active.textColor = style.onActive.textColor =
                    dark ? new Color32(76, 126, 255, 255) : new Color32(0, 50, 230, 255);
                style.onNormal.textColor = text;
            }
            return style;
        }

        static GUIStyle CreateToggle(bool dark)
        {
            // The Inspector override keeps the scaled skin images. Its background property is
            // null in each state, as captured by tests/projects/editorstyles.
            Color text = dark ? new Color32(210, 210, 210, 255) : new Color32(2, 2, 2, 255);
            string skin = dark ? "darkskin" : "lightskin";
            var style = new GUIStyle
            {
                name = "toggle",
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                imagePosition = ImagePosition.ImageLeft,
                border = dark ? new RectOffset(16, 0, 15, 0) : new RectOffset(15, 0, 13, 0),
                overflow = dark ? new RectOffset(0, 0, -3, 1) : new RectOffset(0, 0, -2, 2),
                padding = new RectOffset(17, 0, 0, 0),
                margin = new RectOffset(3, 3, 2, 2),
                contentOffset = new Vector2(0, 1),
                richText = false,
            };
            SetToggleState(style.normal, skin, "", text);
            SetToggleState(style.active, skin, " act", text);
            SetToggleState(style.focused, skin, " focus", text);
            SetToggleState(style.onNormal, skin, " on", text);
            SetToggleState(style.onActive, skin, " on act", dark ? text : Color.black);
            SetToggleState(style.onFocused, skin, " on focus", text);
            style.hover.textColor = style.onHover.textColor = text;
            return style;
        }

        /// <summary>The popup style, "MiniPopup", as captured by tests/projects/editorstyles
        /// (both themes): its text colours, the skin's scaled images in the normal, active and
        /// focused states, a fixed height of 18.</summary>
        static GUIStyle CreatePopup(bool dark)
        {
            Color text = dark ? new Color32(228, 228, 228, 255) : new Color32(9, 9, 9, 255);
            Color pressed = dark ? new Color32(210, 210, 210, 255) : Color.black;
            string skin = dark ? "darkskin" : "lightskin";
            var style = new GUIStyle
            {
                name = "MiniPopup",
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                imagePosition = ImagePosition.ImageLeft,
                border = new RectOffset(6, 14, 0, 0),
                margin = new RectOffset(3, 3, 2, 2),
                padding = new RectOffset(4, 16, 0, 1),
                overflow = dark ? new RectOffset(0, 0, 0, 2) : new RectOffset(0, 0, 0, 1),
                fixedHeight = 18,
                stretchWidth = true,
                richText = false,
            };
            style.normal.scaledBackgrounds = new[] { SkinImage(skin, "mini popup@2x") };
            style.active.scaledBackgrounds = new[] { SkinImage(skin, "mini popup act@2x") };
            style.focused.scaledBackgrounds = new[] { SkinImage(skin, "mini popup focus@2x") };
            style.normal.textColor = style.hover.textColor = style.onNormal.textColor = style.onHover.textColor = text;
            style.active.textColor = style.focused.textColor = style.onActive.textColor = style.onFocused.textColor = pressed;
            return style;
        }

        /// <summary>The help box style, "HelpBox", as captured by tests/projects/editorstyles
        /// (both themes): word-wrapped 10 pt text, the skin's scaled images where Unity ships
        /// them (light normal and both themes' onNormal), and padding/margin/border.</summary>
        static GUIStyle CreateHelpBox(bool dark)
        {
            Color text = dark ? new Color32(189, 189, 189, 255) : new Color32(22, 22, 22, 255);
            Color onNormalText = dark ? new Color32(210, 210, 210, 255) : Color.black;
            string skin = dark ? "darkskin" : "lightskin";
            var style = new GUIStyle
            {
                name = "HelpBox",
                fontSize = 10,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                imagePosition = ImagePosition.ImageLeft,
                border = new RectOffset(4, 4, 4, 4),
                margin = new RectOffset(3, 3, 2, 2),
                padding = new RectOffset(4, 4, 3, 3),
                stretchWidth = true,
                wordWrap = true,
                richText = false,
            };
            if (!dark)
                style.normal.scaledBackgrounds = new[] { SkinImage(skin, "helpbox@2x") };
            style.onNormal.scaledBackgrounds = new[] { SkinImage(skin, "OL box on@2x") };
            style.normal.textColor = style.hover.textColor = style.active.textColor = style.focused.textColor =
                style.onHover.textColor = style.onActive.textColor = style.onFocused.textColor = text;
            style.onNormal.textColor = onNormalText;
            return style;
        }

        static Texture2D SkinImage(string skin, string name)
        {
            string path = $"builtin skins/{skin}/images/{name}.png";
            return Unbound.UIElements.UiResources.EditorLoad(path) as Texture2D
                ?? throw new InvalidOperationException($"Unbound: Inspector image '{path}' is unavailable.");
        }

        static void SetToggleState(GUIStyleState state, string skin, string suffix, Color text)
        {
            string path = $"builtin skins/{skin}/images/toggle{suffix}@2x.png";
            var texture = Unbound.UIElements.UiResources.EditorLoad(path) as Texture2D;
            if (texture == null) throw new InvalidOperationException($"Unbound: Inspector toggle image '{path}' is unavailable.");
            state.textColor = text;
            state.scaledBackgrounds = new[] { texture };
        }
    }

    internal static class EditorFonts
    {
        const string StandardFontPath = "Fonts/Inter/Inter-Regular.ttf";
        const string BoldFontPath = "Fonts/Inter/Inter-SemiBold.ttf";
        const string MiniFontPath = "Fonts/Inter/Inter-Small.ttf";

        static Font s_Standard;
        static Font s_StandardUnmeasured;
        static Font s_Bold;
        static Font s_Mini;

        internal static Font Standard => Compat.EditorGuiRestMeasured
            ? (s_Standard != null ? s_Standard : s_Standard = LoadEditorFont(StandardFontPath, "Inter-Regular"))
            : (s_StandardUnmeasured != null ? s_StandardUnmeasured : s_StandardUnmeasured = MakeFont("Inter-Regular"));
        internal static Font Bold => s_Bold != null ? s_Bold : s_Bold = LoadEditorFont(BoldFontPath, "Inter-SemiBold");
        internal static Font Mini => s_Mini != null ? s_Mini : s_Mini = LoadEditorFont(MiniFontPath, "Inter-Small");

        static Font LoadEditorFont(string resourcePath, string fallbackName)
        {
            var font = Unbound.UIElements.UiResources.EditorLoad(resourcePath) as Font;
            if (font != null) return font;
            if (Unbound.Runtime.Native.IsReady)
                Debug.LogWarning($"Unbound: Editor font '{resourcePath}' is unavailable in Editor resources; falling back to OS font '{fallbackName}'.");
            return MakeFont(fallbackName);
        }

        static Font MakeFont(string name)
        {
            // A dynamic font of the OS font of that name (new Font(name) is an empty custom font).
            var font = Font.CreateDynamicFontFromOSFont(name, 16);
            font.name = name;
            return font;
        }
    }

    public sealed partial class EditorGUIUtility : GUIUtility
    {
        internal static event Action<Rect, SerializedProperty> beginProperty;

        internal static void NotifyBeginProperty(Rect position, SerializedProperty property) => beginProperty?.Invoke(position, property);

        internal static bool HasCurrentWindowKeyFocus()
        {
            if (Compat.EditorKeyFocusRequiresGUI) CheckOnGUI(requireCurrentEvent: true);
            return Event.current != null && Application.isFocused;
        }

        internal static new bool CanHaveKeyboardFocus(int id) => GUIUtility.CanHaveKeyboardFocus(id);

        internal static new int GetSearchIndexOfControlIDList() => GUIUtility.GetSearchIndexOfControlIDList();

        internal static new void SetSearchIndexOfControlIDList(int index) => GUIUtility.SetSearchIndexOfControlIDList(index);

        [Unbound.EditorFaithful("measured: tests/projects/editorui EditorGUIUtility.singleLineHeight")]
        public static float singleLineHeight => 18f;

        [Unbound.EditorFaithful("measured: tests/projects/editorui EditorGUIUtility.standardVerticalSpacing")]
        public static float standardVerticalSpacing => 2f;

        public static bool wideMode { get; set; }

        public static bool editingTextField
        {
            get => EditorGUI.RecycledTextEditor.s_ActuallyEditing;
            set => EditorGUI.RecycledTextEditor.s_ActuallyEditing = value;
        }

        /// <summary>The width of the editor view being drawn: only an OnGUI has one.</summary>
        public static float currentViewWidth
        {
            get
            {
                if (Event.current == null) throw new ArgumentException("You can only call GUI functions from inside OnGUI.");
                return s_CurrentViewWidth > 0f ? s_CurrentViewWidth : contextWidth;
            }
            internal set => s_CurrentViewWidth = value;
        }

        // Unity's override of the view width (InspectorElement and PropertyField set it); a view's
        // GUI starts without one (Unity's HostView.OldOnGUI resets the GUI state).
        internal static float s_CurrentViewWidth;

        public static GUIContent IconContent(string name) => IconContentCore(name, null, true);

        /// <summary>A built-in or project editor icon (the pro skin's "d_" ones first; a name none
        /// has logs an error); <paramref name="text"/> is parsed for a "|tooltip" suffix on 6000.0.</summary>
        public static GUIContent IconContent(string name, string text) => IconContentCore(name, text, true);

        internal static GUIContent IconContent(string name, bool logError) => IconContentCore(name, null, logError);

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static GUIContent IconContent(string name, string text, bool logError)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.IconContent");
                return default;
            }
            return IconContentCore(name, text, logError);
        }

        static GUIContent IconContentCore(string name, string text, bool logError)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
                return new GUIContent { image = EditorIcons.Load(name, logError) };
            if (name == null) throw new ArgumentNullException("key", "Key cannot be null.");
            if (s_IconGUIContents.TryGetValue(name, out var gc))
                return gc;
            gc = new GUIContent();
            if (text != null)
            {
                var parts = GetNameAndTooltipString(text);
                if (parts[2] != null) gc.tooltip = parts[2];
            }
            gc.image = logError ? LoadIconRequired(name) : LoadIcon(name);
            s_IconGUIContents[name] = gc;
            return gc;
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static GUIContent IconContent<T>(string text = null) where T : Object
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.IconContent");
                return default;
            }
            return IconContent(FindTexture(typeof(T)), text);
        }

        static GUIContent IconContent(Texture icon, string text)
        {
            if (text != null && s_IconGUIContents.TryGetValue(text, out var gc))
                return gc;
            gc = new GUIContent { image = icon };
            if (text != null)
            {
                var parts = GetNameAndTooltipString(text);
                if (parts[2] != null) gc.tooltip = parts[2];
                s_IconGUIContents[text] = gc;
            }
            return gc;
        }

        public static Texture2D FindTexture(string name) => EditorIcons.Find(name);

        public static Vector2 GetIconSize() => s_IconSize;

        public static void SetIconSize(Vector2 size) => s_IconSize = size;

        static Vector2 s_IconSize;

        public static Texture2D whiteTexture => Texture2D.whiteTexture;

        static readonly GUIContent s_ObjectContent = new GUIContent();

        /// <summary>An object's label and icon as object fields show them: "Name (Type)" for
        /// Components and ScriptableObjects, "Name" for other live objects, "None (Type)" or
        /// "Missing (Type)" for null/destroyed references, and "&lt;no type&gt;" when untyped.
        /// The tooltip is left as it is (empty). Matches the Unity 6000.0.71f1 Editor
        /// (tests/projects/objectbinding, tests/projects/editorui).</summary>
        public static GUIContent ObjectContent(Object obj, Type type) =>
            ObjectContent(obj, type, obj is null ? 0 : obj.GetInstanceID(), showNullIcon: true);

        internal static GUIContent ObjectContent(Object obj, Type type, bool showNullIcon) =>
            ObjectContent(obj, type, obj is null ? 0 : obj.GetInstanceID(), showNullIcon);

        internal static GUIContent ObjectContent(Object obj, Type type, int instanceID, bool showNullIcon = true)
        {
            if (obj != null)
            {
                var objType = obj.GetType();
                s_ObjectContent.text = FormatObjectNameWithInfo(obj);
                // Unity's C#: the object's mini thumbnail (a texture is its own picture,
                // tests/projects/searchobjectfield texture.display); other families keep the class
                // icon by name.
                s_ObjectContent.image = Compat.EditorTitlebarMeasured
                    ? AssetPreview.MiniThumbnail(obj) ?? EditorIcons.Placeholder
                    : obj is Texture2D texture
                        ? texture
                        : EditorIcons.Load(objType.Name + " Icon", logError: false) ?? EditorIcons.Placeholder;
            }
            else if (type != null)
            {
                var prefix = instanceID != 0 ? "Missing (" : "None (";
                s_ObjectContent.text = prefix + ObjectNames.NicifyVariableName(type.Name) + ")";
                s_ObjectContent.image = showNullIcon
                    ? ((Compat.EditorTitlebarMeasured ? AssetPreview.MiniTypeThumbnail(type) : EditorIcons.Load(type.Name + " Icon", logError: false))
                        ?? EditorIcons.Placeholder)
                    : null;
            }
            else
            {
                s_ObjectContent.text = "<no type>";
                s_ObjectContent.image = null;
            }
            return s_ObjectContent;
        }

        internal static GUIContent ObjectContentForProperty(Object obj, Type type, SerializedProperty property)
        {
            if (obj == null && type == null && property != null && property.isValid)
            {
                s_ObjectContent.text = property.objectReferenceStringValue;
                s_ObjectContent.image = null;
                return s_ObjectContent;
            }
            if (property != null && property.isValid)
                return ObjectContent(obj, type, property.objectReferenceInstanceIDValue, showNullIcon: false);
            return ObjectContent(obj, type, showNullIcon: false);
        }

        /// <summary>The system copy buffer: the same system-wide clipboard, and the same in-process
        /// copy, as <see cref="GUIUtility.systemCopyBuffer"/>.</summary>
        public static string systemCopyBuffer
        {
            get => GUIUtility.systemCopyBuffer;
            set => GUIUtility.systemCopyBuffer = value;
        }
    }

    /// <summary>
    /// The Editor's built-in icons, the textures of the installation's `unity editor resources`, as
    /// the Unity 6000.0.71f1 Editor finds them (tests/projects/editortitlebar icons, icons/content,
    /// thumbnails): a name is the skin's "d_" variant first, then the name; each is looked for as
    /// `icons/processed/&lt;name&gt;.asset`, then `icons/&lt;name&gt;.png`; IconContent then takes a
    /// resource of that bare name anywhere in the resources ("toggle on", "Warning"), FindTexture
    /// does not. A class's icon is `icons/processed/&lt;namespace&gt;/&lt;Class&gt; Icon.asset`. Without
    /// an installation (managed tests) a name of Editor/Data/editor-icons-&lt;family&gt;.txt gives a
    /// placeholder of one transparent texel. Results are kept per name and skin.
    /// </summary>
    internal static class EditorIcons
    {
        static HashSet<string> s_Names;
        static readonly Dictionary<string, Texture2D>[] s_Found =
            { new Dictionary<string, Texture2D>(StringComparer.Ordinal), new Dictionary<string, Texture2D>(StringComparer.Ordinal),
              new Dictionary<string, Texture2D>(StringComparer.Ordinal), new Dictionary<string, Texture2D>(StringComparer.Ordinal) };
        static readonly Dictionary<Type, Texture2D>[] s_ClassIcons = { new Dictionary<Type, Texture2D>(), new Dictionary<Type, Texture2D>() };
        static readonly Dictionary<Type, Texture2D>[] s_OwnClassIcons = { new Dictionary<Type, Texture2D>(), new Dictionary<Type, Texture2D>() };

        internal static void ClearDomainCaches()
        {
            s_ClassIcons[0].Clear();
            s_ClassIcons[1].Clear();
            s_OwnClassIcons[0].Clear();
            s_OwnClassIcons[1].Clear();
        }
        static readonly Dictionary<string, Texture2D> s_Placeholders = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
        static Texture2D s_Placeholder;

        internal static Texture2D Placeholder => s_Placeholder ??= new Texture2D(1, 1) { name = "Unbound Icon" };

        static HashSet<string> Names
        {
            get
            {
                if (s_Names != null) return s_Names;
                var names = new HashSet<string>(StringComparer.Ordinal);
                using var stream = typeof(EditorIcons).Assembly.GetManifestResourceStream($"Unbound.editor-icons-{Compat.DefaultFamily}.txt");
                if (stream != null)
                {
                    using var reader = new StreamReader(stream);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                        if (line.Length > 0) names.Add(line);
                }
                return s_Names = names;
            }
        }

        /// <summary>The icon of exactly this name (a skin's prefix included), or null.</summary>
        internal static Texture2D LoadNamed(string name) => string.IsNullOrEmpty(name) ? null : Inner(name, byName: true);

        /// <summary>FindTexture's icon: the skin's at the icon paths only.</summary>
        internal static Texture2D Find(string name) => Lookup(name, byName: false);

        /// <summary>IconContent's icon: the skin's at the icon paths, else a resource of that bare
        /// name; a name nothing has logs an error.</summary>
        internal static Texture2D Load(string name, bool logError)
        {
            var icon = Lookup(name, byName: true);
            if (icon == null && logError && !string.IsNullOrEmpty(name))
                Debug.LogError($"Unable to load the icon: '{name}'.\nNote that either full project path should be used (with extension) or just the icon name if the icon is located in the following location: 'Assets/Editor Default Resources/Icons/' (without extension, since png is assumed)");
            return icon;
        }

        static Texture2D Lookup(string name, bool byName)
        {
            if (string.IsNullOrEmpty(name)) return null;
            bool dark = EditorGUIUtility.isProSkin;
            var found = s_Found[(dark ? 2 : 0) + (byName ? 1 : 0)];
            if (found.TryGetValue(name, out var icon)) return icon;
            icon = dark ? Inner(DarkName(name), byName) ?? Inner(name, byName) : Inner(name, byName);
            found[name] = icon;
            return icon;
        }

        /// <summary>The dark skin's name: "d_" before the file name.</summary>
        static string DarkName(string name)
        {
            int slash = name.LastIndexOf('/');
            return slash < 0 ? "d_" + name : name.Substring(0, slash + 1) + "d_" + name.Substring(slash + 1);
        }

        static Texture2D Inner(string name, bool byName)
        {
            if (!Unbound.Runtime.Native.IsReady) return Names.Contains(name) ? PlaceholderNamed(name) : null;
            return Unbound.UIElements.UiResources.EditorLoad("icons/processed/" + name + ".asset") as Texture2D
                ?? Unbound.UIElements.UiResources.EditorLoad("icons/" + name + ".png") as Texture2D
                ?? (byName ? Unbound.UIElements.UiResources.EditorLoadByName(name) as Texture2D : null);
        }

        /// <summary>The icon of a class or of its nearest base class that has one, the skin's first;
        /// null when none has. An engine class, or a script class in a namespace, has the icon
        /// `icons/processed/&lt;namespace&gt;/&lt;Class&gt; Icon.asset` (measured: a script class
        /// UnityEngine.UI.Image has the Image icon, a script class GameManager without a namespace
        /// not the GameManager one, a script ScriptableObject UnityEngine.Timeline.SignalAsset and a
        /// subclass of it the SignalAsset one, tests/projects/editortitlebar thumbnails/scripts).</summary>
        internal static Texture2D ClassIcon(Type type)
        {
            bool dark = EditorGUIUtility.isProSkin;
            var icons = s_ClassIcons[dark ? 1 : 0];
            if (icons.TryGetValue(type, out var icon)) return icon;
            for (var t = type; icon == null && t != null && t != typeof(Object); t = t.BaseType)
                icon = OwnClassIcon(t);
            icons[type] = icon;
            return icon;
        }

        /// <summary>A class's own icon (no base class's), or null.</summary>
        internal static Texture2D OwnClassIcon(Type t)
        {
            bool engine = EditorHooks.IsEngineOrEditorAssembly(t.Assembly);
            if (!engine && string.IsNullOrEmpty(t.Namespace)) return null;
            bool dark = EditorGUIUtility.isProSkin;
            var cache = s_OwnClassIcons[dark ? 1 : 0];
            if (cache.TryGetValue(t, out var cached)) return cached;
            string name = t.Name + " Icon";
            Texture2D icon;
            if (!Unbound.Runtime.Native.IsReady)
            {
                icon = Names.Contains(dark ? "d_" + name : name) ? PlaceholderNamed(dark ? "d_" + name : name) : null;
            }
            else
            {
                string folder = string.IsNullOrEmpty(t.Namespace) ? "" : t.Namespace.ToLowerInvariant().Replace('.', '/') + "/";
                icon = dark ? Unbound.UIElements.UiResources.EditorLoad("icons/processed/" + folder + "d_" + name + ".asset") as Texture2D : null;
                icon ??= Unbound.UIElements.UiResources.EditorLoad("icons/processed/" + folder + name + ".asset") as Texture2D;
            }
            cache[t] = icon;
            return icon;
        }

        /// <summary>One transparent texel (managed tests, which have no installation).</summary>
        static Texture2D PlaceholderNamed(string name)
        {
            if (s_Placeholders.TryGetValue(name, out var tex)) return tex;
            tex = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = name };
            tex.SetPixel(0, 0, Color.clear);
            tex.Apply();
            return s_Placeholders[name] = tex;
        }
    }
}
