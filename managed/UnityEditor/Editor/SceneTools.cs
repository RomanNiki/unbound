using System;
using Unbound.Runtime;
using UnityEditor.EditorTools;
using UnityEngine;

namespace UnityEditor
{
    public enum ViewTool
    {
        None = -1,
        Orbit = 0,
        Pan = 1,
        Zoom = 2,
        FPS = 3,
    }

    public enum Tool
    {
        View = 0,
        Move = 1,
        Rotate = 2,
        Scale = 3,
        Rect = 4,
        Transform = 5,
        Custom = 6,
        None = -1,
    }

    public enum PivotMode
    {
        Center = 0,
        Pivot = 1,
    }

    public enum PivotRotation
    {
        Local = 0,
        Global = 1,
    }

    /// <summary>The scene view's tools: the active one, view/hidden flags, handle transform state
    /// and the handle pivot settings, kept in the Editor preferences "PivotMode", "PivotRotation"
    /// and "RectBlueprintMode" as the Editor keeps them, with the events the Editor raises when
    /// they change (measured: tests/projects/editorload tools.*, tests/projects/editortoolsapi).
    /// No scene view draws them.</summary>
    public sealed partial class Tools
    {
        internal static ViewTool s_LockedViewTool = ViewTool.None;
        internal static int s_ButtonDown = -1;
        internal static bool s_Hidden;
        internal static bool vertexDragging;
        internal static Vector3 handleOffset;
        internal static Vector3 localHandleOffset;

        static PivotMode? s_PivotMode;
        static PivotRotation? s_PivotRotation;
        static bool? s_RectBlueprintMode;
        static ViewTool s_ViewTool = ViewTool.Pan;
        static Quaternion s_GlobalHandleRotation = Quaternion.identity;
        static Vector3 s_HandlePosition;
        static bool s_HandlePositionComputed;
        static Vector3 s_LockHandlePosition;
        static bool s_LockHandlePositionActive;
        static int s_LockedLayers;
        static Event s_VertexDraggingShortcutEvent;

#pragma warning disable 618
        [Obsolete("Use EditorTools.activeToolDidChange or EditorTools.activeToolWillChange")]
        internal delegate void OnToolChangedFunc(Tool from, Tool to);

        [Obsolete("Use EditorTools.activeToolDidChange or EditorTools.activeToolWillChange")]
        internal static OnToolChangedFunc onToolChanged;
#pragma warning restore 618

        internal static void NotifyToolChanged(EditorTool previous, EditorTool active)
        {
            if (!Compat.EditorToolsUtilsMeasured) return;
#pragma warning disable 618
            onToolChanged?.Invoke(
                EditorToolUtility.GetEnumWithEditorTool(previous),
                EditorToolUtility.GetEnumWithEditorTool(active));
#pragma warning restore 618
        }

        internal static void ClearDomainState()
        {
            s_VertexDraggingShortcutEvent = null;
        }

        static Tools()
        {
            Selection.selectionChanged += OnSelectionChange;
            Undo.undoRedoEvent += OnUndoRedo;
        }

        public static Tool current
        {
            get => Compat.EditorToolsManagerMeasured
                ? EditorToolUtility.GetEnumWithEditorTool(EditorToolManager.GetActiveTool())
                : ToolManager.Current;
            set
            {
                if (Compat.EditorToolsManagerMeasured)
                {
                    var tool = EditorToolUtility.GetEditorToolWithEnum(value);
                    if (value != Tool.None && tool is NoneTool)
                        return;
                    EditorToolManager.activeTool = tool;
                    return;
                }
                ToolManager.Select(value);
            }
        }

        [Unbound.EditorFaithful("headless/batch Unbound has no tool views to repaint")]
        internal static void SyncToolEnum() { }

        /// <summary>Raised when the pivot mode changes to another value.</summary>
        public static event Action pivotModeChanged;

        /// <summary>Raised when the pivot rotation changes to another value.</summary>
        public static event Action pivotRotationChanged;

        /// <summary>Raised when the active view tool changes to another value.</summary>
        public static event Action viewToolChanged;

        public static ViewTool viewTool
        {
            get => s_ViewTool;
            set
            {
                if (s_ViewTool == value) return;
                s_ViewTool = value;
                viewToolChanged?.Invoke();
            }
        }

        /// <summary>Whether the view tool is active: either locked to a non-None view tool or the
        /// active tool is <see cref="Tool.View"/> (matches Unity 6000.0.71f1, tests/projects/editortoolsapi).</summary>
        public static bool viewToolActive => s_LockedViewTool != ViewTool.None || current == Tool.View;

        public static bool hidden
        {
            get => s_Hidden;
            set => s_Hidden = value;
        }

        public static bool rectBlueprintMode
        {
            get => s_RectBlueprintMode ??= EditorPrefs.GetBool("RectBlueprintMode", false);
            set
            {
                if (rectBlueprintMode == value) return;
                s_RectBlueprintMode = value;
                EditorPrefs.SetBool("RectBlueprintMode", value);
            }
        }

        public static PivotMode pivotMode
        {
            get => s_PivotMode ??= (PivotMode)EditorPrefs.GetInt("PivotMode", 0);
            set
            {
                if (pivotMode == value) return;
                s_PivotMode = value;
                EditorPrefs.SetInt("PivotMode", (int)value);
                InvalidateHandlePosition();
                pivotModeChanged?.Invoke();
            }
        }

        internal static int GetPivotMode() => (int)pivotMode;

        public static PivotRotation pivotRotation
        {
            get => s_PivotRotation ??= (PivotRotation)EditorPrefs.GetInt("PivotRotation", 0);
            set
            {
                if (pivotRotation == value) return;
                s_PivotRotation = value;
                EditorPrefs.SetInt("PivotRotation", (int)value);
                pivotRotationChanged?.Invoke();
            }
        }

        public static Quaternion handleRotation
        {
            get => pivotRotation switch
            {
                PivotRotation.Global => s_GlobalHandleRotation,
                PivotRotation.Local => handleLocalRotation,
                _ => Quaternion.identity,
            };
            set
            {
                if (pivotRotation == PivotRotation.Global)
                    s_GlobalHandleRotation = value;
            }
        }

        static bool SupportsRectLayout(Transform t) => t is RectTransform && t.parent is RectTransform;

        internal static Quaternion handleLocalRotation
        {
            get
            {
                Transform t = Selection.activeTransform;
                if (t == null) return Quaternion.identity;
                if (rectBlueprintMode && SupportsRectLayout(t))
                    return t.parent.rotation;
                return t.rotation;
            }
        }

        internal static Vector3 cachedHandlePosition
        {
            get
            {
                if (!s_HandlePositionComputed)
                {
                    s_HandlePosition = GetHandlePosition();
                    s_HandlePositionComputed = true;
                }
                return s_HandlePosition;
            }
        }

        internal static void InvalidateHandlePosition() => s_HandlePositionComputed = false;

        public static Vector3 handlePosition
        {
            get
            {
                Transform t = Selection.activeTransform;
                if (t == null)
                    return new Vector3(Mathf.Infinity, Mathf.Infinity, Mathf.Infinity);
                if (s_LockHandlePositionActive)
                    return s_LockHandlePosition;
                return cachedHandlePosition;
            }
        }

        internal static Vector3 GetHandlePosition()
        {
            Transform t = Selection.activeTransform;
            if (t == null)
                return new Vector3(Mathf.Infinity, Mathf.Infinity, Mathf.Infinity);

            Vector3 totalOffset = handleOffset + handleRotation * localHandleOffset;
            switch (pivotMode)
            {
                case PivotMode.Center:
                    if (!Compat.SceneViewHelpersMeasured)
                    {
                        Stubs.Ignored("UnityEditor.Tools.handlePosition(PivotMode.Center)",
                            "selection bounds are not computed; returns activeTransform.position plus handle offsets");
                        return t.position + totalOffset;
                    }
                    if (current == Tool.Rect)
                    {
                        Stubs.Ignored("UnityEditor.Tools.handlePosition(PivotMode.Center)",
                            "Tool.Rect selection bounds in handle space are not computed; using Transform positions");
                    }
                    return CalculateSelectionBoundsCenter(t) + totalOffset;
                case PivotMode.Pivot:
                    if (current == Tool.Rect && rectBlueprintMode && SupportsRectLayout(t))
                        return t.parent.TransformPoint(new Vector3(t.localPosition.x, t.localPosition.y, 0f)) + totalOffset;
                    return t.position + totalOffset;
                default:
                    return new Vector3(Mathf.Infinity, Mathf.Infinity, Mathf.Infinity);
            }
        }

        static Vector3 CalculateSelectionBoundsCenter(Transform fallback)
        {
            var transforms = Selection.transforms;
            bool hasBounds = false;
            bool hasUnmeasuredBounds = false;
            Bounds combined = default;
            if (transforms != null)
            {
                for (int i = 0; i < transforms.Length; i++)
                {
                    var tr = transforms[i];
                    if (tr == null) continue;
                    if (!hasUnmeasuredBounds && HasUnmeasuredCenterBounds(tr))
                        hasUnmeasuredBounds = true;
                    if (!hasBounds)
                    {
                        combined = new Bounds(tr.position, Vector3.zero);
                        hasBounds = true;
                    }
                    else
                    {
                        combined.Encapsulate(tr.position);
                    }
                }
            }
            if (hasUnmeasuredBounds)
            {
                Stubs.Ignored("UnityEditor.Tools.handlePosition(PivotMode.Center)",
                    "child/component selection bounds (RectTransform, children, Renderer, Collider, Collider2D, Terrain) are not computed; using Transform positions");
            }
            return hasBounds ? combined.center : fallback.position;
        }

        static bool HasUnmeasuredCenterBounds(Transform tr) =>
            tr is RectTransform
            || tr.childCount > 0
            || tr.GetComponent<Renderer>() != null
            || tr.GetComponent<Collider>() != null
            || tr.GetComponent<Collider2D>() != null
            || tr.GetComponent<Terrain>() != null;

        internal static void OnSelectionChange()
        {
            ResetGlobalHandleRotation();
            InvalidateHandlePosition();
            localHandleOffset = Vector3.zero;
        }

        internal static void OnUndoRedo(in UndoRedoInfo info) => OnSelectionChange();

        internal static void ResetGlobalHandleRotation() => s_GlobalHandleRotation = Quaternion.identity;

        internal static void LockHandlePosition(Vector3 pos)
        {
            s_LockHandlePosition = pos;
            s_LockHandlePositionActive = true;
        }

        internal static void LockHandlePosition() => LockHandlePosition(handlePosition);

        internal static void UnlockHandlePosition() => s_LockHandlePositionActive = false;

        public static int lockedLayers
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Tools.lockedLayers");
                    return default;
                }
                return s_LockedLayers;
            }
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            set
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Tools.lockedLayers");
                    return;
                }
                if (s_LockedLayers != value)
                {
                    s_LockedLayers = value;
                    EditorGUIUtility.SetLockedLayers(value);
                }
            }
        }

        internal static Event vertexDraggingShortcutEvent
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Tools.vertexDraggingShortcutEvent");
                    return default;
                }
                if (s_VertexDraggingShortcutEvent == null)
                {
                    s_VertexDraggingShortcutEvent = new Event
                    {
                        type = EventType.KeyDown,
                        keyCode = KeyCode.V,
                        modifiers = EventModifiers.None,
                    };
                }
                return s_VertexDraggingShortcutEvent;
            }
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            set
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Tools.vertexDraggingShortcutEvent");
                    return;
                }
                s_VertexDraggingShortcutEvent = value;
            }
        }

        [Unbound.EditorFaithful("headless/batch Unbound has no tool views to repaint")]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static void RepaintAllToolViews()
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Tools.RepaintAllToolViews");
                return;
            }
            SceneView.RepaintAll();
        }

        public static Rect handleRect
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Tools.handleRect");
                    return default;
                }
                if (SceneView.currentDrawingSceneView == null) throw MonoExceptions.NullReference();
                Stubs.NotImplemented("UnityEditor.Tools.handleRect");
                return default;
            }
        }

        public static Quaternion handleRectRotation
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Tools.handleRectRotation");
                    return default;
                }
                if (SceneView.currentDrawingSceneView == null) throw MonoExceptions.NullReference();
                Stubs.NotImplemented("UnityEditor.Tools.handleRectRotation");
                return default;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static void LockHandleRectRotation()
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Tools.LockHandleRectRotation");
                return;
            }
            if (SceneView.currentDrawingSceneView == null) throw MonoExceptions.NullReference();
            Stubs.NotImplemented("UnityEditor.Tools.LockHandleRectRotation");
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static void UnlockHandleRectRotation()
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Tools.UnlockHandleRectRotation");
                return;
            }
        }
    }
}

namespace UnityEditor.EditorTools
{
    /// <summary>The active tool and tool context. The first query of the context starts it
    /// (raising activeContextChanged); the first read of Tools.current also starts the Move tool
    /// (raising the tool change events); choosing another tool raises them again (measured:
    /// tests/projects/editorload tools.*).</summary>
    public static partial class ToolManager
    {
        static Tool s_Current = Tool.Move;
        static bool s_ToolStarted, s_ContextStarted;
        static Action s_ActiveContextChanging;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.ToolManager." + member);
            return false;
        }

        /// <summary>Raised before the active tool changes.</summary>
        public static event Action activeToolChanging;

        /// <summary>Raised after the active tool changed.</summary>
        public static event Action activeToolChanged;

        /// <summary>Raised before the active tool context changes.</summary>
        public static event Action activeContextChanging
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            add { if (Measured(nameof(activeContextChanging))) s_ActiveContextChanging += value; }
            remove => s_ActiveContextChanging -= value;
        }

        /// <summary>Raised when the tool context changes: when the first query starts it.</summary>
        public static event Action activeContextChanged;

        /// <summary>The active tool's class; none until a tool starts.</summary>
        public static Type activeToolType
        {
            get
            {
                if (Compat.EditorToolsManagerMeasured)
                {
                    var tool = EditorToolManager.activeTool;
                    return tool != null ? tool.GetType() : null;
                }
                if (!s_ToolStarted) return null;
                return EditorType(s_Current switch
                {
                    Tool.View => "UnityEditor.ViewModeTool",
                    Tool.Move => "UnityEditor.MoveTool",
                    Tool.Rotate => "UnityEditor.RotateTool",
                    Tool.Scale => "UnityEditor.ScaleTool",
                    Tool.Rect => "UnityEditor.RectTool",
                    Tool.Transform => "UnityEditor.TransformTool",
                    _ => "UnityEditor.NoneTool",
                });
            }
        }

        public static Type activeContextType
        {
            get
            {
                if (Compat.EditorToolsManagerMeasured)
                    return EditorToolManager.activeToolContext.GetType();
                StartContext();
                return EditorType("UnityEditor.EditorTools.GameObjectToolContext");
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void SetActiveContext(Type context)
        {
            if (!Measured(nameof(SetActiveContext))) return;
            if (context != null && (!typeof(EditorToolContext).IsAssignableFrom(context) || context.IsAbstract))
                throw new ArgumentException("Type must be assignable to EditorToolContext, and not abstract.", "context");

            var ctx = context != null ? context : typeof(GameObjectToolContext);
            if (EditorToolUtility.IsComponentEditor(ctx))
            {
                var inst = EditorToolManager.GetComponentContext(ctx, true);
                if (inst == null)
                    throw new InvalidOperationException("The current selection does not contain any objects editable " +
                        $"by the component tool of type: {context}");
                EditorToolManager.activeToolContext = inst;
            }
            else
            {
                EditorToolManager.activeToolContext = EditorToolManager.GetSingleton(ctx) as EditorToolContext;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void SetActiveContext<T>() where T : EditorToolContext
        {
            if (!Measured(nameof(SetActiveContext))) return;
            SetActiveContext(typeof(T));
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void SetActiveTool<T>() where T : EditorTool
        {
            if (!Measured(nameof(SetActiveTool))) return;
            SetActiveTool(typeof(T));
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void SetActiveTool(Type type)
        {
            if (!Measured(nameof(SetActiveTool))) return;
            if (type == null || !typeof(EditorTool).IsAssignableFrom(type) || type.IsAbstract)
                throw new ArgumentException("Type must be assignable to EditorTool, and not abstract.");

            if (EditorToolUtility.IsComponentEditor(type))
            {
                var tool = EditorToolManager.GetComponentTool(type);
                if (tool == null)
                    throw new InvalidOperationException("The current selection does not contain any objects editable " +
                        $"by the component tool of type: {type}");
                if (!tool.IsAvailable())
                    throw new InvalidOperationException($"Cannot activate {type} tool because it is currently not available (the tool's IsAvailable() method returned false).");
                SetActiveTool(tool);
                return;
            }

            SetActiveTool((EditorTool)EditorToolManager.GetSingleton(type));
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void SetActiveTool(EditorTool tool)
        {
            if (!Measured(nameof(SetActiveTool))) return;
            EditorToolManager.activeTool = tool;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void RestorePreviousTool()
        {
            if (!Measured(nameof(RestorePreviousTool))) return;
            var prev = EditorToolUtility.GetEditorToolWithEnum(EditorToolManager.previousTool);
            if (!(prev is NoneTool))
                EditorToolManager.activeTool = prev;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void RestorePreviousPersistentTool()
        {
            if (!Measured(nameof(RestorePreviousPersistentTool))) return;
            EditorToolManager.RestorePreviousPersistentTool();
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static bool IsActiveTool(EditorTool tool) =>
            Measured(nameof(IsActiveTool)) && EditorToolManager.activeTool == tool;

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static bool IsActiveContext(EditorToolContext context) =>
            Measured(nameof(IsActiveContext)) && EditorToolManager.activeToolContext == context;

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        [Unbound.EditorFaithful("headless/batch Unbound has no SceneView transform-tools overlay to rebuild")]
        public static void RefreshAvailableTools()
        {
            Measured(nameof(RefreshAvailableTools));
        }

        internal static void ActiveToolWillChange()
        {
            if (!Measured(nameof(ActiveToolWillChange))) return;
            activeToolChanging?.Invoke();
#pragma warning disable 618
            EditorTools.ActiveToolWillChange();
#pragma warning restore 618
        }

        internal static void ActiveToolDidChange()
        {
            if (!Measured(nameof(ActiveToolDidChange))) return;
            activeToolChanged?.Invoke();
#pragma warning disable 618
            EditorTools.ActiveToolDidChange();
#pragma warning restore 618
        }

        internal static void ActiveContextWillChange()
        {
            if (!Measured(nameof(ActiveContextWillChange))) return;
            s_ActiveContextChanging?.Invoke();
        }

        internal static void ActiveContextDidChange()
        {
            if (!Measured(nameof(ActiveContextDidChange))) return;
            activeContextChanged?.Invoke();
        }

        internal static System.Collections.Generic.IEnumerable<Type> allContextsExceptGameObject
        {
            get
            {
                if (!Measured(nameof(allContextsExceptGameObject))) yield break;
                foreach (var ctx in EditorToolManager.componentContexts)
                    yield return ctx.editorType;
                foreach (var ctx in EditorToolUtility.availableGlobalToolContexts)
                    if (ctx.editor != typeof(GameObjectToolContext))
                        yield return ctx.editor;
            }
        }

        [UnityEditor.ShortcutManagement.Shortcut("Tools/Enter GameObject Mode", typeof(ToolShortcutContext))]
        internal static void ExitToolContext()
        {
            if (!Measured(nameof(ExitToolContext))) return;
            SetActiveContext<GameObjectToolContext>();
        }

        [UnityEditor.ShortcutManagement.Shortcut("Tools/Cycle Tool Modes", typeof(ToolShortcutContext), KeyCode.G)]
        internal static void CycleToolContexts()
        {
            if (!Measured(nameof(CycleToolContexts))) return;
            if (EditorToolUtility.toolContextsInProject < 2)
                return;

            var active = EditorToolManager.activeToolContext;
            using var all = allContextsExceptGameObject.GetEnumerator();
            if (!all.MoveNext())
                return;

            if (active is GameObjectToolContext)
            {
                SetActiveContext(all.Current);
                return;
            }

            while (all.Current != active.GetType())
            {
                if (!all.MoveNext())
                {
                    SetActiveContext(all.Current);
                    return;
                }
            }

            if (all.MoveNext())
                SetActiveContext(all.Current);
            else
                SetActiveContext<GameObjectToolContext>();
        }

        internal static Tool Current
        {
            get
            {
                StartContext();
                if (!s_ToolStarted)
                {
                    s_ToolStarted = true;
                    Change(Tool.Move);
                }
                return s_Current;
            }
        }

        /// <summary>Chooses a built-in tool; Custom, with no custom tool to choose, selects none
        /// (measured: tests/projects/editorload tools.current_Custom).</summary>
        internal static void Select(Tool tool)
        {
            StartContext();
            if (tool == Tool.Custom) tool = Tool.None;
            if (s_ToolStarted && tool == s_Current) return;
            s_ToolStarted = true;
            Change(tool);
        }

        static void StartContext()
        {
            if (s_ContextStarted) return;
            s_ContextStarted = true;
            activeContextChanged?.Invoke();
        }

        static void Change(Tool tool)
        {
            activeToolChanging?.Invoke();
            s_Current = tool;
            activeToolChanged?.Invoke();
            Tools.InvalidateHandlePosition();
        }

        // The built-in tools are the Editor's own classes, found by name.
        static Type EditorType(string name) => typeof(ToolManager).Assembly.GetType(name);
    }
}
