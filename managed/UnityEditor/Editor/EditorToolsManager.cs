#define UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;
using UnityObject = UnityEngine.Object;

namespace UnityEditor.EditorTools
{
    public partial interface IDrawSelectedHandles
    {
        void OnDrawHandles();
    }

    internal partial interface IEditor
    {
        void SetTarget(UnityObject value);
        void SetTargets(UnityObject[] value);
        UnityObject target { get; }
        IEnumerable<UnityObject> targets { get; }
    }

    public abstract partial class ToolAttribute : Attribute
    {
        public const int defaultPriority = 1000;

        string m_DisplayName;
        Type m_TargetContext;
        Type m_TargetType;
        Type m_VariantGroup;
        int m_ToolPriority = defaultPriority;
        int m_VariantPriority = defaultPriority;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.ToolAttribute." + member);
            return false;
        }

        public string displayName
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get => Measured(nameof(displayName)) ? m_DisplayName : default;
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            set { if (Measured(nameof(displayName))) m_DisplayName = value; }
        }

        public Type targetType
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get => Measured(nameof(targetType)) ? m_TargetType : default;
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            set { if (Measured(nameof(targetType))) m_TargetType = value; }
        }

        public Type targetContext
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get => Measured(nameof(targetContext)) ? m_TargetContext : default;
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            set { if (Measured(nameof(targetContext))) m_TargetContext = value; }
        }

        public int toolPriority
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get => Measured(nameof(toolPriority)) ? m_ToolPriority : default;
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            set { if (Measured(nameof(toolPriority))) m_ToolPriority = value; }
        }

        public Type variantGroup
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get => Measured(nameof(variantGroup)) ? m_VariantGroup : default;
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            set { if (Measured(nameof(variantGroup))) m_VariantGroup = value; }
        }

        public int variantPriority
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get => Measured(nameof(variantPriority)) ? m_VariantPriority : default;
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            set { if (Measured(nameof(variantPriority))) m_VariantPriority = value; }
        }

        ToolAttribute() { }

        protected ToolAttribute(string displayName, Type targetType = null, Type editorToolContext = null)
        {
            if (!Measured("ctor")) return;
            m_TargetType = targetType;
            m_DisplayName = displayName;
            if (editorToolContext != null && !typeof(EditorToolContext).IsAssignableFrom(editorToolContext))
                throw new ArgumentException($"{GetType().Name} ({displayName}): editorToolContext type argument must " +
                    "be of type EditorToolContext", "editorToolContext");
            m_TargetContext = editorToolContext;
        }
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed partial class EditorToolAttribute : ToolAttribute
    {
        static bool Measured()
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.EditorToolAttribute.ctor");
            return false;
        }

        public EditorToolAttribute(string displayName, Type componentToolTarget = null)
            : base(displayName, componentToolTarget)
        {
            Measured();
        }

        public EditorToolAttribute(string displayName, Type componentToolTarget, Type editorToolContext)
            : base(displayName, componentToolTarget, editorToolContext)
        {
            Measured();
        }

        public EditorToolAttribute(
            string displayName,
            Type componentToolTarget,
            Type editorToolContext,
            Type variantGroup)
            : this(displayName, componentToolTarget, editorToolContext, defaultPriority, variantGroup, defaultPriority) { }

        public EditorToolAttribute(
            string displayName,
            Type componentToolTarget,
            Type editorToolContext,
            int toolPriority,
            Type variantGroup)
            : this(displayName, componentToolTarget, editorToolContext, toolPriority, variantGroup, defaultPriority) { }

        public EditorToolAttribute(
            string displayName,
            Type componentToolTarget,
            Type editorToolContext,
            int toolPriority,
            Type variantGroup,
            int variantPriority)
            : base(displayName, componentToolTarget, editorToolContext)
        {
            if (!Measured()) return;
            this.toolPriority = toolPriority;
            this.variantGroup = variantGroup;
            this.variantPriority = variantPriority;
        }
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public partial class EditorToolContextAttribute : ToolAttribute
    {
        public EditorToolContextAttribute(string displayName = "", Type targetType = null)
            : base(displayName, targetType)
        {
            if (!Compat.EditorToolsManagerMeasured)
                Stubs.NotImplemented("UnityEditor.EditorTools.EditorToolContextAttribute.ctor");
        }
    }

    public abstract partial class EditorTool : ScriptableObject, IEditor
    {
        bool m_Active;

        [HideInInspector]
        [SerializeField]
        internal UnityObject[] m_Targets;

        [HideInInspector]
        [SerializeField]
        internal UnityObject m_Target;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.EditorTool." + member);
            return false;
        }

        protected EditorTool()
        {
            Measured("ctor");
        }

        public IEnumerable<UnityObject> targets
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get
            {
                if (!Measured(nameof(targets))) return Array.Empty<UnityObject>();
                if (m_Targets != null && m_Targets.Length > 0)
                    return m_Targets;
                return Selection.objects;
            }
        }

        public UnityObject target
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get
            {
                if (!Measured(nameof(target))) return null;
                return m_Target == null ? Selection.activeObject : m_Target;
            }
        }

        public virtual GUIContent toolbarIcon
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get
            {
                Measured(nameof(toolbarIcon));
                return null;
            }
        }

        public virtual bool gridSnapEnabled
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get
            {
                Measured(nameof(gridSnapEnabled));
                return false;
            }
        }

        internal void Activate()
        {
            if (!Measured(nameof(Activate))) return;
            if (m_Active || this != EditorToolManager.activeTool) return;
            OnActivated();
            m_Active = true;
        }

        internal void Deactivate()
        {
            if (!Measured(nameof(Deactivate))) return;
            if (!m_Active) return;
            OnWillBeDeactivated();
            m_Active = false;
        }

        internal void ForceMarkInactiveForDomainReload() => m_Active = false;

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual void OnActivated() { Measured(nameof(OnActivated)); }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual void OnWillBeDeactivated() { Measured(nameof(OnWillBeDeactivated)); }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual void OnToolGUI(EditorWindow window) { Measured(nameof(OnToolGUI)); }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual void PopulateMenu(DropdownMenu menu) { Measured(nameof(PopulateMenu)); }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual bool IsAvailable() => Measured(nameof(IsAvailable));

        void IEditor.SetTarget(UnityObject value)
        {
            if (!Measured("SetTarget")) return;
            m_Target = value;
        }

        void IEditor.SetTargets(UnityObject[] value)
        {
            if (!Measured("SetTargets")) return;
            m_Targets = value;
        }
    }

    public abstract partial class EditorToolContext : ScriptableObject, IEditor
    {
        bool m_Active;

        [HideInInspector]
        [SerializeField]
        internal UnityObject[] m_Targets;

        [HideInInspector]
        [SerializeField]
        internal UnityObject m_Target;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.EditorToolContext." + member);
            return false;
        }

        protected EditorToolContext()
        {
            Measured("ctor");
        }

        public IEnumerable<UnityObject> targets
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get
            {
                if (!Measured(nameof(targets))) return Array.Empty<UnityObject>();
                return m_Targets != null && m_Targets.Length > 0 ? m_Targets : Selection.objects;
            }
        }

        public UnityObject target
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get
            {
                if (!Measured(nameof(target))) return null;
                return m_Target == null ? Selection.activeObject : m_Target;
            }
        }

        internal void Activate()
        {
            if (!Measured(nameof(Activate))) return;
            if (m_Active || this != EditorToolManager.activeToolContext) return;
            OnActivated();
            m_Active = true;
        }

        internal void Deactivate()
        {
            if (!Measured(nameof(Deactivate))) return;
            if (!m_Active) return;
            OnWillBeDeactivated();
            m_Active = false;
        }

        internal void ForceMarkInactiveForDomainReload() => m_Active = false;

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual void OnActivated() { Measured(nameof(OnActivated)); }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual void OnWillBeDeactivated() { Measured(nameof(OnWillBeDeactivated)); }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual void PopulateMenu(DropdownMenu menu) { Measured(nameof(PopulateMenu)); }

        void IEditor.SetTarget(UnityObject value)
        {
            if (!Measured("SetTarget")) return;
            m_Target = value;
        }

        void IEditor.SetTargets(UnityObject[] value)
        {
            if (!Measured("SetTargets")) return;
            m_Targets = value;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual void OnToolGUI(EditorWindow window) { Measured(nameof(OnToolGUI)); }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public Type ResolveTool(Tool tool)
        {
            if (!Measured(nameof(ResolveTool))) return null;
            switch (tool)
            {
                case Tool.None:
                    return typeof(NoneTool);
                case Tool.View:
                    return typeof(ViewModeTool);
                case Tool.Custom:
                    return null;
                default:
                    var resolved = GetEditorToolType(tool);
                    if (resolved != null && (!typeof(EditorTool).IsAssignableFrom(resolved) || resolved.IsAbstract))
                    {
                        Debug.LogError($"Tool context \"{GetType()}\" resolved {tool} to an invalid EditorTool type. " +
                            "Resolved types must inherit EditorTool and not be abstract.");
                        return null;
                    }
                    return resolved;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        protected virtual Type GetEditorToolType(Tool tool)
        {
            if (!Measured(nameof(GetEditorToolType))) return null;
            switch (tool)
            {
                case Tool.Move:
                    return typeof(MoveTool);
                case Tool.Rotate:
                    return typeof(RotateTool);
                case Tool.Scale:
                    return typeof(ScaleTool);
                case Tool.Rect:
                    return typeof(RectTool);
                case Tool.Transform:
                    return typeof(TransformTool);
                default:
                    throw new ArgumentException("EditorToolContext should only be used to resolve transform tools. " +
                        "View, Custom, and None are not applicable.");
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public virtual IEnumerable<Type> GetAdditionalToolTypes()
        {
            Measured(nameof(GetAdditionalToolTypes));
            return Enumerable.Empty<Type>();
        }
    }

    [EditorToolContext, Icon(k_IconPath)]
    public sealed partial class GameObjectToolContext : EditorToolContext
    {
        const string k_IconPath = "GameObject Icon";

        GameObjectToolContext() { }
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [Obsolete("EditorTools has been deprecated. Use ToolManager instead (UnityUpgradable) -> ToolManager")]
    public static partial class EditorTools
    {
        static Action s_ActiveToolChanging;
        static Action s_ActiveToolChanged;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.EditorTools." + member);
            return false;
        }

        public static Type activeToolType
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            get => Measured(nameof(activeToolType)) ? ToolManager.activeToolType : null;
        }

        public static event Action activeToolChanging
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            add { if (Measured(nameof(activeToolChanging))) s_ActiveToolChanging += value; }
            remove => s_ActiveToolChanging -= value;
        }

        public static event Action activeToolChanged
        {
            [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
            add { if (Measured(nameof(activeToolChanged))) s_ActiveToolChanged += value; }
            remove => s_ActiveToolChanged -= value;
        }

        internal static void ActiveToolWillChange()
        {
            if (!Measured(nameof(ActiveToolWillChange))) return;
            s_ActiveToolChanging?.Invoke();
        }

        internal static void ActiveToolDidChange()
        {
            if (!Measured(nameof(ActiveToolDidChange))) return;
            s_ActiveToolChanged?.Invoke();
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
            ToolManager.SetActiveTool(type);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void SetActiveTool(EditorTool tool)
        {
            if (!Measured(nameof(SetActiveTool))) return;
            ToolManager.SetActiveTool(tool);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void RestorePreviousTool()
        {
            if (!Measured(nameof(RestorePreviousTool))) return;
            ToolManager.RestorePreviousTool();
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static void RestorePreviousPersistentTool()
        {
            if (!Measured(nameof(RestorePreviousPersistentTool))) return;
            // Matches Unity 6000.0.71f1 Editor (tests/projects/editortoolsmanager old.restorePersist_calls_restorePrev).
            ToolManager.RestorePreviousTool();
        }

        [Unbound.ImplementedIn(Compat.EditorToolsManagerFamily)]
        public static bool IsActiveTool(EditorTool tool) =>
            Measured(nameof(IsActiveTool)) && ToolManager.IsActiveTool(tool);
    }

    internal partial class ToolShortcutContext : UnityEditor.ShortcutManagement.IShortcutContext
    {
        static Type s_SceneHierarchyWindowType;

        static Type SceneHierarchyWindowType =>
            s_SceneHierarchyWindowType ??= typeof(EditorWindow).Assembly.GetType("UnityEditor.SceneHierarchyWindow");

        public ToolShortcutContext()
        {
            if (!Compat.EditorToolsManagerMeasured)
                Stubs.NotImplemented("UnityEditor.EditorTools.ToolShortcutContext.ctor");
        }

        public bool active
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorTools.ToolShortcutContext.active");
                    return false;
                }
                var focus = EditorWindow.focusedWindow;
                if (focus == null) return false;
                if (focus is SceneView) return true;
                var hierType = SceneHierarchyWindowType;
                return hierType != null && hierType.IsInstanceOfType(focus);
            }
        }
    }

    internal partial struct NullTargetKey { }

    [Serializable]
    internal partial struct EditorTypeAssociation : ISerializationCallbackReceiver
    {
        [SerializeField]
        string m_TargetContext, m_TargetBehaviour, m_EditorType, m_VariantGroup;

        Type m_TargetContextType;
        Type m_TargetBehaviourType;
        Type m_EditorTypeVal;
        Type m_VariantGroupType;
        int m_Priority;
        int m_VariantPriority;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.EditorTypeAssociation." + member);
            return false;
        }

        public Type targetContext
        {
            readonly get => Measured(nameof(targetContext)) ? m_TargetContextType : null;
            private set => m_TargetContextType = value;
        }

        public Type targetBehaviour
        {
            readonly get => Measured(nameof(targetBehaviour)) ? m_TargetBehaviourType : null;
            private set => m_TargetBehaviourType = value;
        }

        public Type editor
        {
            readonly get => Measured(nameof(editor)) ? m_EditorTypeVal : null;
            private set => m_EditorTypeVal = value;
        }

        public Type variantGroup
        {
            readonly get => Measured(nameof(variantGroup)) ? m_VariantGroupType : null;
            private set => m_VariantGroupType = value;
        }

        public int priority
        {
            readonly get => Measured(nameof(priority)) ? m_Priority : default;
            private set => m_Priority = value;
        }

        public int variantPriority
        {
            readonly get => Measured(nameof(variantPriority)) ? m_VariantPriority : default;
            private set => m_VariantPriority = value;
        }

        static ToolAttribute FindToolAttribute(Type editor, Type attributeType)
        {
            if (editor == null || attributeType == null) return null;
            return EditorToolUtility.GetDirectToolAttribute(editor, attributeType);
        }

        public EditorTypeAssociation(Type editor, Type attributeType)
        {
            m_TargetContext = m_TargetBehaviour = m_EditorType = m_VariantGroup = null;
            m_TargetContextType = m_TargetBehaviourType = m_EditorTypeVal = m_VariantGroupType = null;
            m_Priority = 0;
            m_VariantPriority = 0;
            if (!Measured("ctor")) return;

            this.editor = editor;
            var attrib = FindToolAttribute(editor, attributeType);
            targetBehaviour = attrib?.targetType ?? typeof(NullTargetKey);
            targetContext = attrib?.targetContext;
            variantGroup = attrib?.variantGroup;
            priority = attrib?.toolPriority ?? ToolAttribute.defaultPriority;
            variantPriority = attrib?.variantPriority ?? ToolAttribute.defaultPriority;
        }

        public void OnBeforeSerialize()
        {
            if (!Measured(nameof(OnBeforeSerialize))) return;
            m_TargetContext = m_TargetContextType?.AssemblyQualifiedName;
            m_TargetBehaviour = m_TargetBehaviourType?.AssemblyQualifiedName;
            m_EditorType = m_EditorTypeVal?.AssemblyQualifiedName;
            m_VariantGroup = m_VariantGroupType?.AssemblyQualifiedName;
        }

        public void OnAfterDeserialize()
        {
            if (!Measured(nameof(OnAfterDeserialize))) return;
            if (!string.IsNullOrEmpty(m_TargetContext))
                m_TargetContextType = Type.GetType(m_TargetContext);
            if (!string.IsNullOrEmpty(m_TargetBehaviour))
                m_TargetBehaviourType = Type.GetType(m_TargetBehaviour);
            if (!string.IsNullOrEmpty(m_EditorType))
                m_EditorTypeVal = Type.GetType(m_EditorType);
            if (!string.IsNullOrEmpty(m_VariantGroup))
                m_VariantGroupType = Type.GetType(m_VariantGroup);
        }
    }

    [Serializable]
    internal partial class ComponentEditor
    {
        internal enum EditorToolScope
        {
            NotInitialized = 0,
            ToolContext = 1,
            ComponentTool = 2,
            ManipulationToolOverride = 3,
        }

        [SerializeField]
        bool m_LockedInspector;

        [SerializeField]
        Editor m_Inspector;

        [SerializeField]
        ScriptableObject m_Editor;

        EditorTypeAssociation m_EditorTypeAssociation;
        public readonly ActiveEditorTracker tracker;
        public List<Editor> additionalEditors;
        public EditorToolScope m_EditorToolScope;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.ComponentEditor." + member);
            return false;
        }

        public Editor inspector => Measured(nameof(inspector)) ? m_Inspector : null;
        public Type editorType => Measured(nameof(editorType)) ? m_EditorTypeAssociation.editor : null;
        public EditorTypeAssociation typeAssociation => Measured(nameof(typeAssociation)) ? m_EditorTypeAssociation : default;
        public bool lockedInspector => Measured(nameof(lockedInspector)) && m_LockedInspector;
        public EditorToolScope editorToolScope => Measured(nameof(editorToolScope)) ? m_EditorToolScope : default;
        public UnityObject editor => Measured(nameof(editor)) ? m_Editor : null;

        public T GetEditor<T>() where T : ScriptableObject, IEditor =>
            Measured(nameof(GetEditor)) ? m_Editor as T : null;

        public ComponentEditor(EditorTypeAssociation typeAssociation, ActiveEditorTracker tracker, Editor inspector)
        {
            if (!Measured("ctor")) return;
            if (typeAssociation.editor == null)
                throw new ArgumentNullException("typeAssociation");
            if (!typeof(IEditor).IsAssignableFrom(typeAssociation.editor)
                || !typeof(UnityObject).IsAssignableFrom(typeAssociation.editor))
                throw new ArgumentException("Tool type must implement UnityEngine.ScriptableObject, IEditor.", "typeAssociation");

            this.tracker = tracker;
            m_Inspector = inspector;
            m_LockedInspector = tracker != null && tracker.IsLockedNoStub;
            m_EditorTypeAssociation = typeAssociation;
            m_EditorToolScope = EditorToolScope.NotInitialized;
        }

        public UnityObject target => Measured(nameof(target)) && m_Inspector != null ? m_Inspector.target : null;

        public UnityObject[] targets
        {
            get
            {
                if (!Measured(nameof(targets))) return Array.Empty<UnityObject>();
                if (m_Inspector == null) return Array.Empty<UnityObject>();
                if (additionalEditors == null)
                    return m_Inspector.targets;
                var objects = new List<UnityObject>(m_Inspector.targets);
                foreach (var additionalInspector in additionalEditors)
                    foreach (var additionalTarget in additionalInspector.targets)
                        if (!objects.Contains(additionalTarget))
                            objects.Add(additionalTarget);
                return objects.ToArray();
            }
        }

        public void AddInspector(Editor addlInspector)
        {
            if (!Measured(nameof(AddInspector))) return;
            if (additionalEditors == null)
                additionalEditors = new List<Editor> { addlInspector };
            else
                additionalEditors.Add(addlInspector);
        }

        public UnityObject InstantiateEditor()
        {
            if (!Measured(nameof(InstantiateEditor))) return null;
            var toolType = editorType;
            m_Editor = ScriptableObject.CreateInstanceWithoutCallbacks(toolType);
            if (m_Editor == null) return null;
            ((IEditor)m_Editor).SetTargets(targets);
            ((IEditor)m_Editor).SetTarget(target);
            m_Editor.RunCreationCallbacks();
            m_Editor.hideFlags = HideFlags.DontSave;

            if (m_Editor is EditorToolContext)
                m_EditorToolScope = EditorToolScope.ToolContext;
            else if (m_Editor is EditorTool tool &&
                     EditorToolUtility.GetEnumWithEditorTool(tool, EditorToolManager.activeToolContext) != Tool.Custom)
                m_EditorToolScope = EditorToolScope.ManipulationToolOverride;
            else
                m_EditorToolScope = EditorToolScope.ComponentTool;

            return m_Editor;
        }
    }

    internal partial class EditorToolCache
    {
        readonly Type m_AttributeType;
        EditorTypeAssociation[] s_AvailableEditorTypeAssociations;
        readonly Dictionary<Type, EditorTypeAssociation> m_ToolMetaData = new Dictionary<Type, EditorTypeAssociation>();
        readonly Dictionary<Type, List<EditorTypeAssociation>> s_EditorTargetCache = new Dictionary<Type, List<EditorTypeAssociation>>();

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.EditorToolCache." + member);
            return false;
        }

        public EditorToolCache(Type attributeType)
        {
            if (!Measured("ctor")) return;
            if (!typeof(ToolAttribute).IsAssignableFrom(attributeType))
                throw new ArgumentException("Attribute type must inherit ToolAttribute.", "attributeType");
            m_AttributeType = attributeType;
        }

        internal void Clear()
        {
            s_AvailableEditorTypeAssociations = null;
            m_ToolMetaData.Clear();
            s_EditorTargetCache.Clear();
        }

        public int Count => Measured(nameof(Count)) ? availableEditorTypeAssociations.Length : 0;

        EditorTypeAssociation[] availableEditorTypeAssociations
        {
            get
            {
                if (s_AvailableEditorTypeAssociations == null)
                {
                    var editorTools = TypeCache.GetTypesWithAttribute(m_AttributeType)
                        .Where(x => !x.IsAbstract)
                        .ToArray();
                    s_AvailableEditorTypeAssociations = new EditorTypeAssociation[editorTools.Length];
                    for (int i = 0; i < editorTools.Length; i++)
                        s_AvailableEditorTypeAssociations[i] = new EditorTypeAssociation(editorTools[i], m_AttributeType);
                }
                return s_AvailableEditorTypeAssociations;
            }
        }

        public EditorTypeAssociation GetMetaData(Type toolType)
        {
            if (!Measured(nameof(GetMetaData))) return default;
            if (!m_ToolMetaData.TryGetValue(toolType, out var data))
                m_ToolMetaData.Add(toolType, data = new EditorTypeAssociation(toolType, m_AttributeType));
            return data;
        }

        public Type GetTargetType(Type editorType)
        {
            if (!Measured(nameof(GetTargetType))) return null;
            for (int i = 0, c = availableEditorTypeAssociations.Length; i < c; i++)
                if (availableEditorTypeAssociations[i].editor == editorType)
                    return availableEditorTypeAssociations[i].targetBehaviour == typeof(NullTargetKey)
                        ? null
                        : availableEditorTypeAssociations[i].targetBehaviour;
            return null;
        }

        internal IEnumerable<EditorTypeAssociation> GetEditorsForTargetType(Type target)
        {
            if (!Measured(nameof(GetEditorsForTargetType))) return Array.Empty<EditorTypeAssociation>();
            if (target == null)
                target = typeof(NullTargetKey);

            if (s_EditorTargetCache.TryGetValue(target, out var res))
                return res;

            s_EditorTargetCache.Add(target, res = new List<EditorTypeAssociation>());
            for (int i = 0, c = availableEditorTypeAssociations.Length; i < c; i++)
            {
                var assoc = availableEditorTypeAssociations[i];
                if (assoc.targetBehaviour != null
                    && (assoc.targetBehaviour.IsAssignableFrom(target)
                        || target.IsAssignableFrom(assoc.targetBehaviour)))
                    res.Add(assoc);
            }
            return res;
        }

        void CollectEditorsForTracker(EditorToolContext ctx, ActiveEditorTracker tracker, List<ComponentEditor> editors)
        {
            var trackerEditors = tracker.activeEditors;
            for (int i = 0, c = trackerEditors.Length; i < c; i++)
            {
                var editor = trackerEditors[i];
                var target = editor != null ? editor.target : null;
                if (target == null || EditorUtility.IsPersistent(target))
                    continue;

                var eligible = GetEditorsForTargetType(target.GetType());
                var activeContextType = ctx == null ? typeof(GameObjectToolContext) : ctx.GetType();
                foreach (var association in eligible)
                {
                    if (association.targetContext != null && association.targetContext != activeContextType)
                        continue;

                    var existing = editors.Find(x =>
                        x.editorType == association.editor
                        && (x.target == target || ReferenceEquals(x.tracker, tracker)));

                    if (existing != null)
                        existing.AddInspector(editor);
                    else
                        editors.Add(new ComponentEditor(association, tracker, editor));
                }
            }
        }

        public void InstantiateEditors(EditorToolContext ctx, List<ComponentEditor> editors)
        {
            if (!Measured(nameof(InstantiateEditors))) return;
            editors.Clear();
            var shared = ActiveEditorTracker.sharedTracker;
            var activeTracker = shared.IsLockedNoStub ? ActiveEditorTracker.fallbackTracker : shared;
            CollectEditorsForTracker(ctx, activeTracker, editors);
            foreach (var editor in editors)
                editor.InstantiateEditor();
        }

        public List<EditorTypeAssociation> GetEditorsForVariant(EditorTypeAssociation type)
        {
            var tools = new List<EditorTypeAssociation>();
            if (!Measured(nameof(GetEditorsForVariant))) return tools;
            foreach (var association in availableEditorTypeAssociations)
                if (association.variantGroup == type.variantGroup
                    && association.targetBehaviour == type.targetBehaviour
                    && association.targetContext == type.targetContext)
                    tools.Add(association);
            return tools;
        }
    }

    internal partial struct ToolEntry
    {
        public enum Scope
        {
            BuiltinView = 0,
            BuiltinMove = 1,
            BuiltinRotate = 2,
            BuiltinScale = 3,
            BuiltinRect = 4,
            BuiltinTransform = 5,
            BuiltinAdditional = 6,
            CustomGlobal = 7,
            Component = 8,
        }

        public Scope scope;
        public Type variantGroup;
        public int priority;
        public List<EditorTool> tools;
        public bool componentTool;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.ToolEntry." + member);
            return false;
        }

        public ToolEntry(EditorTypeAssociation meta, Scope scope)
        {
            if (!Measured("ctor"))
            {
                this.scope = default;
                variantGroup = null;
                priority = 0;
                componentTool = false;
                tools = null;
                return;
            }
            this.scope = scope;
            variantGroup = meta.variantGroup;
            priority = meta.priority;
            componentTool = meta.targetBehaviour != null && meta.targetBehaviour != typeof(NullTargetKey);
            tools = new List<EditorTool>();
        }

        public override int GetHashCode()
        {
            if (!Measured(nameof(GetHashCode))) return 0;
            unchecked
            {
                int hash = scope.GetHashCode();
                hash = ((hash << 5) + hash) ^ priority;
                int tail = variantGroup != null
                    ? variantGroup.GetHashCode()
                    : (tools != null && tools.Count > 0 && tools[0] != null ? tools[0].GetType().GetHashCode() : 0);
                return ((hash << 5) + hash) ^ tail;
            }
        }
    }

    [Serializable]
    internal partial class ToolVariantPrefs : ISerializationCallbackReceiver
    {
        readonly Dictionary<Type, Type> m_VariantGroupToActiveTool = new Dictionary<Type, Type>();

        [SerializeField]
        string[] m_Keys, m_Values;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.ToolVariantPrefs." + member);
            return false;
        }

        public ToolVariantPrefs()
        {
            Measured("ctor");
        }

        public Type GetPreferredVariant(Type variantGroup)
        {
            if (!Measured(nameof(GetPreferredVariant))) return null;
            if (variantGroup == null) return null;
            return m_VariantGroupToActiveTool.TryGetValue(variantGroup, out var tool) ? tool : null;
        }

        public void SetPreferredVariant(Type variantGroup, Type tool)
        {
            if (!Measured(nameof(SetPreferredVariant))) return;
            if (variantGroup == null) return;
            m_VariantGroupToActiveTool[variantGroup] = tool;
        }

        internal void EvictDomainTypes(AssemblyLoadContext oldContext)
        {
            if (oldContext == null || m_VariantGroupToActiveTool.Count == 0) return;
            List<Type> remove = null;
            foreach (var pair in m_VariantGroupToActiveTool)
            {
                if (GameDomain.BelongsTo(pair.Key, oldContext) || GameDomain.BelongsTo(pair.Value, oldContext))
                {
                    remove ??= new List<Type>();
                    remove.Add(pair.Key);
                }
            }
            if (remove != null)
                foreach (var k in remove) m_VariantGroupToActiveTool.Remove(k);
        }

        public void OnBeforeSerialize()
        {
            if (!Measured(nameof(OnBeforeSerialize))) return;
            m_Keys = m_VariantGroupToActiveTool.Keys.Select(x => x.AssemblyQualifiedName).ToArray();
            m_Values = m_VariantGroupToActiveTool.Values.Select(x => x?.AssemblyQualifiedName).ToArray();
        }

        public void OnAfterDeserialize()
        {
            if (!Measured(nameof(OnAfterDeserialize))) return;
            if (m_Keys == null || m_Values == null) return;
            for (int i = 0, c = Math.Min(m_Keys.Length, m_Values.Length); i < c; ++i)
            {
                var key = !string.IsNullOrEmpty(m_Keys[i]) ? Type.GetType(m_Keys[i]) : null;
                var val = !string.IsNullOrEmpty(m_Values[i]) ? Type.GetType(m_Values[i]) : null;
                if (key != null && val != null)
                    m_VariantGroupToActiveTool[key] = val;
            }
        }
    }

    internal static partial class EditorToolUtility
    {
        static readonly Regex k_NewLine = new Regex(@"\r|\n", RegexOptions.Compiled | RegexOptions.Multiline);
        static readonly Regex k_TrailingForwardSlashOrWhiteSpace = new Regex(@"[/|\s]*\Z", RegexOptions.Compiled);
        static readonly Regex k_SignificantLetters = new Regex(@"[A-Z][^A-Z]*", RegexOptions.Compiled);

        static EditorToolCache s_ToolCache;
        static EditorToolCache s_ContextCache;
        static readonly Dictionary<Type, GUIContent> s_ToolbarIcons = new Dictionary<Type, GUIContent>();

        static EditorToolCache ToolCache => s_ToolCache ??= new EditorToolCache(typeof(EditorToolAttribute));
        static EditorToolCache ContextCache => s_ContextCache ??= new EditorToolCache(typeof(EditorToolContextAttribute));

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.EditorToolUtility." + member);
            return false;
        }

        internal static void ClearDomainCaches()
        {
            s_ToolCache?.Clear();
            s_ContextCache?.Clear();
            s_ToolbarIcons.Clear();
        }

        internal static IEnumerable<EditorTypeAssociation> GetCustomEditorToolsForType(Type type) =>
            Measured(nameof(GetCustomEditorToolsForType)) ? ToolCache.GetEditorsForTargetType(type) : Array.Empty<EditorTypeAssociation>();

        internal static IEnumerable<EditorTypeAssociation> availableGlobalToolContexts =>
            Measured(nameof(availableGlobalToolContexts)) ? ContextCache.GetEditorsForTargetType(null) : Array.Empty<EditorTypeAssociation>();

        internal static int toolContextsInProject =>
            Measured(nameof(toolContextsInProject)) ? ContextCache.Count : 0;

        internal static string GetToolName(Type tool)
        {
            if (!Measured(nameof(GetToolName))) return null;
            return GetNameFromToolPath(GetToolMenuPath(tool));
        }

        internal static string GetNameFromToolPath(string path)
        {
            if (!Measured(nameof(GetNameFromToolPath))) return null;
            if (path == null) return null;
            int index = path.LastIndexOf("/", StringComparison.Ordinal);
            return index < 0 ? path : path.Substring(index + 1);
        }

        internal static string SanitizeToolPath(string path)
        {
            if (!Measured(nameof(SanitizeToolPath))) return null;
            if (path == null) return null;
            path = k_TrailingForwardSlashOrWhiteSpace.Replace(path, string.Empty);
            return k_NewLine.Replace(path, " ").Trim();
        }

        internal static ToolAttribute GetDirectToolAttribute(Type type, Type attributeType = null)
        {
            if (type == null) return null;
            if (attributeType == typeof(EditorToolAttribute))
                return type.GetCustomAttributes(typeof(EditorToolAttribute), false).FirstOrDefault() as ToolAttribute;
            if (attributeType == typeof(EditorToolContextAttribute))
                return type.GetCustomAttributes(typeof(EditorToolContextAttribute), false).FirstOrDefault() as ToolAttribute;
            foreach (var attr in type.GetCustomAttributes(typeof(ToolAttribute), true))
            {
                if (attr is ToolAttribute ta && (attributeType == null || attributeType.IsInstanceOfType(ta)))
                {
                    var attrType = ta.GetType();
                    foreach (var data in type.CustomAttributes)
                        if (data.AttributeType == attrType)
                            return ta;
                }
            }
            return null;
        }

        internal static string GetToolMenuPath(Type tool)
        {
            if (!Measured(nameof(GetToolMenuPath))) return null;
            if (tool == null) return string.Empty;
            if (typeof(EditorTool).IsAssignableFrom(tool) || typeof(EditorToolContext).IsAssignableFrom(tool))
            {
                var toolAttribute = GetDirectToolAttribute(tool);
                if (toolAttribute != null && !string.IsNullOrEmpty(toolAttribute.displayName))
                {
                    string path = SanitizeToolPath(toolAttribute.displayName);
                    if (!string.IsNullOrEmpty(path))
                        return L10n.Tr(path);
                }
            }
            return L10n.Tr(ObjectNames.NicifyVariableName(tool.Name.Replace("ToolContext", string.Empty)));
        }

        internal static string GetToolMenuPath(EditorTool tool) =>
            Measured(nameof(GetToolMenuPath)) ? GetToolMenuPath(tool != null ? tool.GetType() : typeof(EditorTool)) : null;

        internal static EditorToolAttribute GetEditorToolAttribute(Type type)
        {
            if (!Measured(nameof(GetEditorToolAttribute))) return null;
            if (type == null) return null;
            return (EditorToolAttribute)type.GetCustomAttributes(typeof(EditorToolAttribute), false).FirstOrDefault();
        }

        internal static int GetNonBuiltinToolCount()
        {
            if (!Measured(nameof(GetNonBuiltinToolCount))) return 0;
            var globalEditorTools = GetCustomEditorToolsForType(null)
                .Where(t => EditorToolManager.additionalContextToolTypesCache.All(tc => tc != t.editor));
            return globalEditorTools.Count();
        }

        internal static bool IsComponentEditor(Type type)
        {
            if (!Measured(nameof(IsComponentEditor))) return false;
            var attrib = GetDirectToolAttribute(type);
            return attrib != null && attrib.targetType != null;
        }

        public static void InstantiateComponentContexts(List<ComponentEditor> editors)
        {
            if (!Measured(nameof(InstantiateComponentContexts))) return;
            ContextCache.InstantiateEditors(null, editors);
        }

        public static void InstantiateComponentTools(EditorToolContext ctx, List<ComponentEditor> editors)
        {
            if (!Measured(nameof(InstantiateComponentTools))) return;
            ToolCache.InstantiateEditors(ctx, editors);
        }

        internal static EditorTool GetEditorToolWithEnum(Tool type, EditorToolContext ctx = null)
        {
            if (!Measured(nameof(GetEditorToolWithEnum))) return null;
            var context = ctx == null ? EditorToolManager.activeToolContext : ctx;
            switch (type)
            {
                case Tool.View:
                    return (EditorTool)EditorToolManager.GetSingleton(typeof(ViewModeTool));
                case Tool.Custom:
                    return EditorToolManager.lastCustomTool;
                case Tool.None:
                    return EditorToolManager.GetSingleton<NoneTool>();
                default:
                    var resolved = context.ResolveTool(type);
                    if (resolved == null)
                        goto case Tool.None;

                    if (IsComponentTool(resolved))
                    {
                        var inst = EditorToolManager.GetComponentTool(resolved, true);
                        if (inst == null)
                        {
                            Debug.LogError($"{context} resolved Tool.{type} to a Component tool of type `{resolved}`, but " +
                                "no component matching the target type is in the active selection. The active tool " +
                                "context will be set to the default.");
                            EditorToolManager.activeToolContext = EditorToolManager.GetDefaultContext();
                            return (EditorTool)EditorToolManager.GetSingleton(EditorToolManager.activeToolContext.ResolveTool(type));
                        }
                        if (!inst.IsAvailable())
                        {
                            Debug.LogError($"{context} resolved Tool.{type} to a Component tool of type `{resolved}`, but " +
                                "the matching component tool is not Available with the active selection. The active tool " +
                                "context will be set to the default.");
                            EditorToolManager.activeToolContext = EditorToolManager.GetDefaultContext();
                            return (EditorTool)EditorToolManager.GetSingleton(EditorToolManager.activeToolContext.ResolveTool(type));
                        }
                        return inst;
                    }

                    return (EditorTool)EditorToolManager.GetSingleton(resolved);
            }
        }

        static Tool GetToolTypeInContext(EditorToolContext ctx, Type type)
        {
            for (int i = (int)Tool.Move; i < (int)Tool.Custom; i++)
                if (ctx.ResolveTool((Tool)i) == type)
                    return (Tool)i;
            return Tool.Custom;
        }

        internal static Tool GetEnumWithEditorTool(EditorTool tool, EditorToolContext ctx = null)
        {
            if (!Measured(nameof(GetEnumWithEditorTool))) return default;
            if (tool == null || tool is NoneTool)
                return Tool.None;
            if (tool is ViewModeTool)
                return Tool.View;
            return GetToolTypeInContext(ctx != null ? ctx : EditorToolManager.activeToolContext, tool.GetType());
        }

        internal static bool IsManipulationTool(Tool tool)
        {
            if (!Measured(nameof(IsManipulationTool))) return false;
            return tool == Tool.Move
                || tool == Tool.Rotate
                || tool == Tool.Scale
                || tool == Tool.Rect
                || tool == Tool.Transform;
        }

        internal static bool IsBuiltinOverride(EditorTool tool)
        {
            if (!Measured(nameof(IsBuiltinOverride))) return false;
            if (tool == null) return false;
            if (IsManipulationTool(GetEnumWithEditorTool(tool))) return true;
            var type = tool.GetType();
            foreach (var extra in EditorToolManager.activeToolContext.GetAdditionalToolTypes())
                if (type == extra)
                    return true;
            return false;
        }

        internal static bool IsComponentTool(Type type) =>
            Measured(nameof(IsComponentTool)) && type != null && ToolCache.GetTargetType(type) != null;

        internal static bool IsGlobalTool(EditorTool tool)
        {
            if (!Measured(nameof(IsGlobalTool))) return false;
            if (GetEnumWithEditorTool(tool) == Tool.Custom)
            {
                var type = tool.GetType();
                return !IsComponentTool(type)
                    && !IsManipulationTool(GetEnumWithEditorTool(tool, EditorToolManager.GetDefaultContext()))
                    && !IsBuiltinOverride(tool)
                    && EditorToolManager.additionalContextToolTypesCache.Any(t => t == type);
            }
            return false;
        }

        internal static GUIContent GetToolbarIcon<T>(T obj) where T : IEditor
        {
            if (!Measured(nameof(GetToolbarIcon))) return null;
            if (obj == null) return GetIcon(typeof(T));
            if (obj is EditorTool tool && tool.toolbarIcon != null) return tool.toolbarIcon;
            return GetIcon(obj.GetType());
        }

        static string SignificantLetters(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;

            var folders = s.Split('/');
            var last = folders[folders.Length - 1];
            if (string.IsNullOrEmpty(last))
                return string.Empty;

            var words = last.Trim().Split(' ');
            if (words.Length == 1)
            {
                var matches = k_SignificantLetters.Matches(words[0]);
                if (matches == null || matches.Count == 0)
                    return words[0].Length > 1 ? words[0].Substring(0, 2) : words[0][0].ToString();

                if (matches.Count == 1)
                    return matches[0].Length > 1 ? matches[0].Value.Substring(0, 2) : matches[0].Value[0].ToString();

                return matches[0].Value.Substring(0, 1) + matches[1].Value.Substring(0, 1);
            }

            return words[0].Substring(0, 1) + words[1].Substring(0, 1);
        }

        internal static GUIContent GetIcon(Type editorToolType, bool forceReload = false)
        {
            if (!Measured(nameof(GetIcon))) return null;
            if (editorToolType == null) return new GUIContent();
            if (forceReload)
                s_ToolbarIcons.Remove(editorToolType);
            if (s_ToolbarIcons.TryGetValue(editorToolType, out var res))
                return res;

            res = new GUIContent { tooltip = GetToolName(editorToolType) };
            var iconPath = EditorGUIUtility.GetIconPathFromAttribute(editorToolType);
            if (!string.IsNullOrEmpty(iconPath) && (res.image = EditorGUIUtility.IconContent(iconPath, false)?.image) != null)
                goto ReturnToolbarIcon;
            if ((res.image = EditorGUIUtility.FindTexture(editorToolType)) != null)
                goto ReturnToolbarIcon;
            res.text = SignificantLetters(editorToolType.Name);

        ReturnToolbarIcon:
            if (string.IsNullOrEmpty(res.tooltip))
                res.tooltip = ObjectNames.NicifyVariableName(editorToolType.Name);
            s_ToolbarIcons[editorToolType] = res;
            return res;
        }

        internal static EditorTypeAssociation GetMetaData(Type toolType) =>
            Measured(nameof(GetMetaData)) ? ToolCache.GetMetaData(toolType) : default;

        internal static List<EditorTypeAssociation> GetEditorsForVariant(EditorTypeAssociation type) =>
            Measured(nameof(GetEditorsForVariant)) ? ToolCache.GetEditorsForVariant(type) : new List<EditorTypeAssociation>();
    }

    internal sealed partial class EditorToolManager : ScriptableSingleton<EditorToolManager>
    {
        static EditorToolManager s_CreatedInstance;

        internal static EditorToolContext GetDefaultContext() =>
            GetSingleton<GameObjectToolContext>();

        [SerializeField]
        List<ScriptableObject> m_SingletonObjects = new List<ScriptableObject>();

        [SerializeField]
        EditorTool m_ActiveTool;

        Tool m_PreviousTool = Tool.Move;

        [SerializeField]
        Tool m_LastBuiltinTool = Tool.Move;

        [SerializeField]
        EditorTool m_LastCustomTool;

        [SerializeField]
        ToolVariantPrefs m_VariantPrefs = new ToolVariantPrefs();

        static bool s_ChangingActiveTool;
        static bool s_ChangingActiveContext;

        static Action<EditorTool, EditorTool> s_ActiveToolChanged;
        static Action s_AvailableToolsChanged;

        [SerializeField]
        List<ComponentEditor> m_ComponentTools = new List<ComponentEditor>();

        [SerializeField]
        List<ComponentEditor> m_ComponentContexts = new List<ComponentEditor>();

        internal static IEnumerable<Type> additionalContextToolTypesCache = Enumerable.Empty<Type>();

        [SerializeField]
        EditorToolContext m_ActiveToolContext;

        [Serializable]
        struct ComponentToolCache : ISerializationCallbackReceiver
        {
            [SerializeField]
            string m_ToolType;
            [SerializeField]
            string m_ContextType;

            public Type contextType;
            public Type toolType;
            public UnityObject targetObject;
            public UnityObject[] targetObjects;

            public static readonly ComponentToolCache Empty = new ComponentToolCache(null, null);

            public ComponentToolCache(EditorToolContext context, EditorTool tool)
            {
                bool customTool = IsCustomEditorTool(tool);
                bool customContext = IsCustomToolContext(context);
                if (customTool || customContext)
                {
                    toolType = customTool ? tool.GetType() : null;
                    contextType = customContext ? context.GetType() : null;
                    targetObject = tool?.target;
                    targetObjects = tool?.targets?.ToArray();
                }
                else
                {
                    toolType = null;
                    contextType = null;
                    targetObject = null;
                    targetObjects = null;
                }
                m_ToolType = null;
                m_ContextType = null;
            }

            public bool IsEqual(ComponentEditor other)
            {
                var editor = other?.GetEditor<EditorTool>();
                if (editor == null || targetObjects == null || editor.targets == null)
                    return false;
                return toolType == editor.GetType() && targetObjects.SequenceEqual(editor.targets);
            }

            public override string ToString() => $"Tool: {toolType} Context: {contextType}";

            public void OnBeforeSerialize()
            {
                m_ToolType = toolType?.AssemblyQualifiedName;
                m_ContextType = contextType?.AssemblyQualifiedName;
            }

            public void OnAfterDeserialize()
            {
                if (!string.IsNullOrEmpty(m_ToolType))
                    toolType = Type.GetType(m_ToolType);
                if (!string.IsNullOrEmpty(m_ContextType))
                    contextType = Type.GetType(m_ContextType);
            }
        }

        [SerializeField]
        ComponentToolCache m_PreviousComponentToolCache;

        static bool Measured(string member)
        {
            if (Compat.EditorToolsManagerMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorTools.EditorToolManager." + member);
            return false;
        }

        bool m_Subscribed;

        EditorToolManager() { }

        void OnEnable()
        {
            if (!Compat.EditorToolsManagerMeasured) return;
            s_CreatedInstance ??= this;
            m_Subscribed = true;
            Undo.undoRedoEvent += UndoRedoPerformed;
            ActiveEditorTracker.editorTrackerRebuilt += TrackerRebuilt;
            Selection.selectedObjectWasDestroyed += SelectedObjectWasDestroyed;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeAssemblyReload;

            if (activeTool != null)
                EditorApplication.delayCall += activeTool.Activate;
            if (activeToolContext != null)
                EditorApplication.delayCall += activeToolContext.Activate;
        }

        void OnDisable()
        {
            if (ReferenceEquals(s_CreatedInstance, this)) s_CreatedInstance = null;
            if (!m_Subscribed) return;
            m_Subscribed = false;
            Undo.undoRedoEvent -= UndoRedoPerformed;
            ActiveEditorTracker.editorTrackerRebuilt -= TrackerRebuilt;
            Selection.selectedObjectWasDestroyed -= SelectedObjectWasDestroyed;
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeAssemblyReload;
        }

        internal static void ClearDomainState(AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            var mgr = s_CreatedInstance;
            if (mgr == null) return;

            s_ChangingActiveTool = false;
            s_ChangingActiveContext = false;
            additionalContextToolTypesCache = Enumerable.Empty<Type>();
            mgr.m_PreviousComponentToolCache = ComponentToolCache.Empty;

            if (mgr.m_ActiveTool != null && GameDomain.BelongsTo(mgr.m_ActiveTool.GetType(), oldContext))
            {
                mgr.m_ActiveTool.ForceMarkInactiveForDomainReload();
                mgr.m_ActiveTool = null;
            }
            if (mgr.m_LastCustomTool != null && GameDomain.BelongsTo(mgr.m_LastCustomTool.GetType(), oldContext))
                mgr.m_LastCustomTool = null;
            if (mgr.m_ActiveToolContext != null && GameDomain.BelongsTo(mgr.m_ActiveToolContext.GetType(), oldContext))
            {
                mgr.m_ActiveToolContext.ForceMarkInactiveForDomainReload();
                mgr.m_ActiveToolContext = null;
            }

            for (int i = mgr.m_SingletonObjects.Count - 1; i >= 0; i--)
            {
                var obj = mgr.m_SingletonObjects[i];
                if (obj == null || GameDomain.BelongsTo(obj.GetType(), oldContext))
                {
                    if (obj != null) DestroyImmediate(obj);
                    mgr.m_SingletonObjects.RemoveAt(i);
                }
            }

            for (int i = mgr.m_ComponentTools.Count - 1; i >= 0; i--)
            {
                var ed = mgr.m_ComponentTools[i]?.editor;
                if (ed != null) DestroyImmediate(ed);
            }
            mgr.m_ComponentTools.Clear();

            for (int i = mgr.m_ComponentContexts.Count - 1; i >= 0; i--)
            {
                var ed = mgr.m_ComponentContexts[i]?.editor;
                if (ed != null) DestroyImmediate(ed);
            }
            mgr.m_ComponentContexts.Clear();

            mgr.m_VariantPrefs?.EvictDomainTypes(oldContext);
        }

        public ToolVariantPrefs variantPrefs => Measured(nameof(variantPrefs)) ? m_VariantPrefs : null;

        internal IEnumerable<ComponentEditor> componentTools =>
            Measured(nameof(componentTools)) ? m_ComponentTools : Array.Empty<ComponentEditor>();

        internal static IEnumerable<ComponentEditor> componentContexts =>
            Measured(nameof(componentContexts)) ? instance.m_ComponentContexts : Array.Empty<ComponentEditor>();

        internal static int availableComponentContextCount =>
            Measured(nameof(availableComponentContextCount)) ? instance.m_ComponentContexts.Count : 0;

        internal static event Action<EditorTool, EditorTool> activeToolChanged
        {
            add { if (Measured(nameof(activeToolChanged))) s_ActiveToolChanged += value; }
            remove => s_ActiveToolChanged -= value;
        }

        internal static event Action availableToolsChanged
        {
            add { if (Measured(nameof(availableToolsChanged))) s_AvailableToolsChanged += value; }
            remove => s_AvailableToolsChanged -= value;
        }

        internal static EditorToolContext activeToolContext
        {
            get
            {
                if (!Measured(nameof(activeToolContext))) return null;
                if (instance.m_ActiveToolContext == null)
                {
                    instance.m_ActiveToolContext = GetDefaultContext();
                    ToolManager.ActiveContextDidChange();
                    instance.m_ActiveToolContext.Activate();
                }
                return instance.m_ActiveToolContext;
            }
            set
            {
                if (!Measured(nameof(activeToolContext))) return;
                if (s_ChangingActiveContext)
                {
                    s_ChangingActiveContext = false;
                    throw new InvalidOperationException("Setting the active context from EditorToolContext.OnActivated or EditorToolContext.OnWillBeDeactivated is not allowed.");
                }

                var ctx = value == null ? GetDefaultContext() : value;
                if (ctx == activeToolContext)
                    return;

                s_ChangingActiveContext = true;
                try
                {
                    var tool = Tools.current;
                    var wasAdditionalContextTool = tool == Tool.Custom && activeTool != null && additionalContextToolTypesCache.Contains(activeTool.GetType());
                    var prev = instance.m_ActiveToolContext;

                    if (prev != null)
                        prev.Deactivate();

                    ToolManager.ActiveContextWillChange();
                    instance.m_ActiveToolContext = ctx;

                    ctx.Activate();

                    instance.RebuildAvailableTools();

                    var active = instance.m_ActiveTool;
                    if (EditorToolUtility.IsManipulationTool(tool) || active == null || active is NoneTool)
                    {
                        var resolved = EditorToolUtility.GetEditorToolWithEnum(tool, ctx);
                        for (int i = (int)Tool.Move; (resolved == null || resolved is NoneTool) && i < (int)Tool.Custom; i++)
                            resolved = EditorToolUtility.GetEditorToolWithEnum((Tool)i);
                        activeTool = resolved;
                    }
                    else if (wasAdditionalContextTool)
                    {
                        var isAdditionalContextTool = instance.m_ActiveToolContext.GetAdditionalToolTypes().Contains(activeTool.GetType());
                        if (!isAdditionalContextTool)
                            RestorePreviousPersistentTool();
                    }

                    ToolManager.ActiveContextDidChange();
                }
                finally
                {
                    s_ChangingActiveContext = false;
                }
            }
        }

        internal static EditorTool activeTool
        {
            get => Measured(nameof(activeTool)) ? instance.m_ActiveTool : null;
            set
            {
                if (!Measured(nameof(activeTool))) return;
                if (s_ChangingActiveTool)
                {
                    s_ChangingActiveTool = false;
                    throw new InvalidOperationException("Attempting to set the active tool from EditorTool.OnActivate or EditorTool.OnDeactivate. This is not allowed.");
                }

                var tool = value == null ? GetSingleton<NoneTool>() : value;
                if (tool == instance.m_ActiveTool)
                    return;

                s_ChangingActiveTool = true;
                try
                {
                    ToolManager.ActiveToolWillChange();

                    var previous = instance.m_ActiveTool;
                    var meta = EditorToolUtility.GetMetaData(tool.GetType());

                    if (previous != null)
                    {
                        previous.Deactivate();

                        var previousMeta = EditorToolUtility.GetMetaData(previous.GetType());
                        var previousEnum = EditorToolUtility.GetEnumWithEditorTool(previous, activeToolContext);
                        if (previousEnum != Tool.View
                            && previousEnum != Tool.None
                            && (EditorToolUtility.IsBuiltinOverride(previous) || !EditorToolUtility.IsComponentTool(previous.GetType()))
                            && (meta.variantGroup == null || previousMeta.variantGroup != meta.variantGroup))
                        {
                            instance.m_PreviousTool = previousEnum;
                            if (EditorToolUtility.IsManipulationTool(previousEnum))
                                instance.m_LastBuiltinTool = previousEnum;
                            else
                                instance.m_LastCustomTool = previous;
                        }
                    }

                    instance.m_ActiveTool = tool;
                    instance.m_ActiveTool.Activate();

                    ToolManager.ActiveToolDidChange();
                    s_ActiveToolChanged?.Invoke(previous, instance.m_ActiveTool);
                    Tools.NotifyToolChanged(previous, instance.m_ActiveTool);

                    Tools.SyncToolEnum();
                    Tools.InvalidateHandlePosition();

                    if (meta.variantGroup != null)
                        instance.variantPrefs.SetPreferredVariant(meta.variantGroup, meta.editor);
                }
                finally
                {
                    s_ChangingActiveTool = false;
                }
            }
        }

        void SaveComponentTool()
        {
            m_PreviousComponentToolCache = new ComponentToolCache(m_ActiveToolContext, m_ActiveTool);
        }

        void BeforeAssemblyReload()
        {
            if (m_ActiveTool != null)
                m_ActiveTool.Deactivate();
            if (m_ActiveToolContext != null)
                m_ActiveToolContext.Deactivate();
        }

        internal static void ForceTrackerRebuild()
        {
            if (!Measured(nameof(ForceTrackerRebuild))) return;
            instance.TrackerRebuilt();
        }

        void TrackerRebuilt()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying)
                return;
            RebuildAvailableContexts();
            RebuildAvailableTools();
            EnsureCurrentToolIsNotNull();
        }

        void EnsureCurrentToolIsNotNull()
        {
            if (m_ActiveTool == null)
                RestorePreviousPersistentTool();
        }

        void SelectedObjectWasDestroyed(int id)
        {
            bool componentToolActive = m_ActiveTool != null
                && m_ComponentTools.Any(x => x?.GetEditor<EditorTool>() == m_ActiveTool)
                && m_ActiveTool.m_Targets != null
                && m_ActiveTool.m_Targets.Any(x => x == null || x.GetInstanceID() == id);

            bool componentContextActive = m_ActiveToolContext != null
                && m_ComponentContexts.Any(x => x?.GetEditor<EditorToolContext>() == m_ActiveToolContext)
                && m_ActiveToolContext.targets.Any(x => x == null || x.GetInstanceID() == id);

            if (componentToolActive || componentContextActive)
            {
                SaveComponentTool();
                RestorePreviousPersistentTool();
            }
        }

        void UndoRedoPerformed(in UndoRedoInfo info)
        {
            RestoreCustomEditorTool();
        }

        void RestoreCustomEditorTool()
        {
            var restored = m_ComponentTools.FirstOrDefault(m_PreviousComponentToolCache.IsEqual);
            if (restored != null)
            {
                if (m_PreviousComponentToolCache.contextType != null)
                    activeToolContext = GetComponentContext(m_PreviousComponentToolCache.contextType);
                activeTool = restored.GetEditor<EditorTool>();
            }
            m_PreviousComponentToolCache = ComponentToolCache.Empty;
        }

        void ClearCustomEditorTools()
        {
            foreach (var customEditorTool in m_ComponentTools)
            {
                if (customEditorTool.editor == m_ActiveTool)
                    m_ActiveTool.Deactivate();
                if (customEditorTool.editor != null)
                    DestroyImmediate(customEditorTool.editor);
            }
            m_ComponentTools.Clear();
        }

        void ClearComponentContexts()
        {
            foreach (var context in m_ComponentContexts)
            {
                if (context.GetEditor<EditorToolContext>() == m_ActiveToolContext)
                    m_ActiveToolContext.Deactivate();
                if (context.editor != null)
                    DestroyImmediate(context.editor);
            }
            m_ComponentContexts.Clear();
        }

        void CleanupSingletons()
        {
            for (int i = m_SingletonObjects.Count - 1; i > -1; i--)
                if (m_SingletonObjects[i] == null)
                    m_SingletonObjects.RemoveAt(i);
        }

        internal static T GetSingleton<T>() where T : ScriptableObject =>
            Measured(nameof(GetSingleton)) ? (T)GetSingleton(typeof(T)) : null;

        internal static ScriptableObject GetSingleton(Type type)
        {
            if (!Measured(nameof(GetSingleton))) return null;
            instance.CleanupSingletons();
            if (type == null) return null;
            for (int i = 0; i < instance.m_SingletonObjects.Count; ++i)
                if (instance.m_SingletonObjects[i].GetType() == type)
                    return instance.m_SingletonObjects[i];
            var res = CreateInstance(type);
            res.hideFlags = HideFlags.DontSave;
            instance.m_SingletonObjects.Add(res);
            return res;
        }

        public static EditorTool GetActiveTool()
        {
            if (!Measured(nameof(GetActiveTool))) return null;
            instance.EnsureCurrentToolIsNotNull();
            return instance.m_ActiveTool;
        }

        internal EditorTool lastManipulationTool
        {
            get
            {
                if (!Measured(nameof(lastManipulationTool))) return null;
                var tool = (int)instance.m_LastBuiltinTool;
                var last = EditorToolUtility.GetEditorToolWithEnum((Tool)Mathf.Clamp(tool, (int)Tool.Move, (int)Tool.Custom));
                if (last != null)
                    return last;

                for (int i = (int)Tool.Move; i < (int)Tool.Custom; i++)
                {
                    last = EditorToolUtility.GetEditorToolWithEnum((Tool)i);
                    if (last != null)
                    {
                        activeTool = last;
                        return last;
                    }
                }
                return GetSingleton<MoveTool>();
            }
        }

        internal static Tool previousTool => Measured(nameof(previousTool)) ? instance.m_PreviousTool : default;
        internal static EditorTool lastCustomTool => Measured(nameof(lastCustomTool)) ? instance.m_LastCustomTool : null;

        public static void RestorePreviousPersistentTool()
        {
            if (!Measured(nameof(RestorePreviousPersistentTool))) return;
            activeTool = instance.lastManipulationTool;
        }

        internal static bool TryPopToolState()
        {
            if (!Measured(nameof(TryPopToolState))) return false;
            if (Tools.viewToolActive)
                return false;
            if (!EditorToolUtility.IsBuiltinOverride(activeTool))
            {
                RestorePreviousPersistentTool();
                return true;
            }
            if (ToolManager.activeContextType != typeof(GameObjectToolContext))
            {
                ToolManager.SetActiveContext<GameObjectToolContext>();
                return true;
            }
            return false;
        }

        internal static void OnToolGUI(EditorWindow window)
        {
            if (!Measured(nameof(OnToolGUI))) return;
            activeToolContext.OnToolGUI(window);
            if (Tools.s_Hidden || instance.m_ActiveTool == null)
                return;
            var current = instance.m_ActiveTool;
            using (new EditorGUI.DisabledScope(!current.IsAvailable()))
                current.OnToolGUI(window);
            var evt = Event.current;
            if (evt != null && evt.type == EventType.KeyDown && evt.keyCode == KeyCode.Escape && TryPopToolState())
                evt.Use();
        }

        static bool IsCustomEditorTool(EditorTool tool) =>
            EditorToolUtility.IsComponentTool(tool != null ? tool.GetType() : null);

        static bool IsCustomToolContext(EditorToolContext context) =>
            context != null && context.GetType() != typeof(GameObjectToolContext);

        void RebuildAvailableContexts()
        {
            var activeContextType = activeToolContext.GetType();
            ClearComponentContexts();
            EditorToolUtility.InstantiateComponentContexts(m_ComponentContexts);
            var restoredContext = m_ComponentContexts.Find(x => x.editorType == activeContextType);
            if (restoredContext != null)
                activeToolContext = restoredContext.GetEditor<EditorToolContext>();
        }

        void RebuildAvailableTools()
        {
            var activeComponentTool = new ComponentToolCache(m_ActiveToolContext, activeTool);
            ClearCustomEditorTools();
            EditorToolUtility.InstantiateComponentTools(activeToolContext, m_ComponentTools);
            if (activeComponentTool.toolType != null)
            {
                var restoredTool = m_ComponentTools.Find(x => x.editorType == activeComponentTool.toolType);
                if (restoredTool != null)
                    activeTool = restoredTool.GetEditor<EditorTool>();
                else
                {
                    m_PreviousComponentToolCache = activeComponentTool;
                    RestorePreviousPersistentTool();
                }
            }
            s_AvailableToolsChanged?.Invoke();
        }

        public static T GetComponentContext<T>(bool searchLockedInspectors = false) where T : EditorToolContext =>
            Measured(nameof(GetComponentContext)) ? GetComponentContext(typeof(T), searchLockedInspectors) as T : null;

        public static EditorToolContext GetComponentContext(Type type, bool searchLockedInspectors = false) =>
            Measured(nameof(GetComponentContext))
                ? GetComponentContext(x => x.editorType == type && (searchLockedInspectors || !x.lockedInspector))
                : null;

        internal static EditorToolContext GetComponentContext(Func<ComponentEditor, bool> predicate)
        {
            if (!Measured(nameof(GetComponentContext))) return null;
            foreach (var ctx in instance.m_ComponentContexts)
                if (predicate(ctx))
                    return ctx.GetEditor<EditorToolContext>();
            return null;
        }

        public static void GetComponentContexts(Func<ComponentEditor, bool> predicate, List<EditorToolContext> list)
        {
            if (!Measured(nameof(GetComponentContexts))) return;
            list.Clear();
            foreach (var ctx in instance.m_ComponentContexts)
                if (predicate(ctx))
                    list.Add(ctx.GetEditor<EditorToolContext>());
        }

        internal static int GetCustomEditorToolsCount(bool includeLockedInspectorTools)
        {
            if (!Measured(nameof(GetCustomEditorToolsCount))) return 0;
            return includeLockedInspectorTools
                ? instance.m_ComponentTools.Count
                : instance.m_ComponentTools.Count(x => !x.lockedInspector);
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        internal static T GetComponentTool<T>(bool searchLockedInspectors = false) where T : EditorTool =>
            Measured(nameof(GetComponentTool)) ? GetComponentTool(typeof(T), searchLockedInspectors) as T : null;

        internal static EditorTool GetComponentTool(Type type, bool searchLockedInspectors = false) =>
            Measured(nameof(GetComponentTool)) ? GetComponentTool(x => x.editorType == type, searchLockedInspectors) : null;

        internal static EditorTool GetComponentTool(Func<ComponentEditor, bool> predicate, bool searchLockedInspectors)
        {
            if (!Measured(nameof(GetComponentTool))) return null;
            foreach (var customEditorTool in instance.m_ComponentTools)
            {
                if (!searchLockedInspectors && customEditorTool.lockedInspector)
                    continue;
                if (predicate(customEditorTool) && customEditorTool.editor is EditorTool tool)
                    return tool;
            }
            return null;
        }

        internal static bool GetAvailableTool(EditorTypeAssociation typeAssociation, out EditorTool tool)
        {
            tool = null;
            if (!Measured(nameof(GetAvailableTool))) return false;
            if (typeAssociation.editor == null || !typeof(EditorTool).IsAssignableFrom(typeAssociation.editor) || typeAssociation.editor.IsAbstract)
            {
                Debug.LogError($"Invalid tool type provided by context {activeToolContext}, \"{typeAssociation.editor}\". Type must be assignable to EditorTool, and not abstract.");
                return false;
            }
            if (typeAssociation.targetContext != null && typeAssociation.targetContext != ToolManager.activeContextType)
                return false;
            if (typeAssociation.targetBehaviour != null && typeAssociation.targetBehaviour != typeof(NullTargetKey))
                return (tool = GetComponentTool(typeAssociation.editor, false)) != null;
            tool = (EditorTool)GetSingleton(typeAssociation.editor);
            return true;
        }

        public static void GetComponentToolsForSharedTracker(List<EditorTool> list)
        {
            if (!Measured(nameof(GetComponentToolsForSharedTracker))) return;
            var ctx = activeToolContext.GetType();
            GetComponentTools(x =>
            {
                var targetCtx = x.typeAssociation.targetContext;
                return (targetCtx == null || targetCtx == ctx) && x.editorToolScope == ComponentEditor.EditorToolScope.ComponentTool;
            }, list, false);
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        internal static void GetComponentTools(List<EditorTool> list, bool searchLockedInspectors)
        {
            if (!Measured(nameof(GetComponentTools))) return;
            GetComponentTools(_ => true, list, searchLockedInspectors);
        }

        internal static void GetComponentTools(Func<ComponentEditor, bool> predicate, List<EditorTool> list, bool searchLockedInspectors = false)
        {
            if (!Measured(nameof(GetComponentTools))) return;
            list.Clear();
            foreach (var customEditorTool in instance.m_ComponentTools)
            {
                if (!searchLockedInspectors && customEditorTool.lockedInspector)
                    continue;
                if (predicate(customEditorTool) && customEditorTool.editor is EditorTool tool && tool.IsAvailable())
                    list.Add(tool);
            }
        }

        internal static void InvokeOnSceneGUICustomEditorTools()
        {
            if (!Measured(nameof(InvokeOnSceneGUICustomEditorTools))) return;
            foreach (var context in instance.m_ComponentContexts)
                if (context.editor is IDrawSelectedHandles handle)
                    handle.OnDrawHandles();
            foreach (var tool in instance.m_ComponentTools)
                if (tool.editor is IDrawSelectedHandles handle)
                    handle.OnDrawHandles();
        }

        public static void GetAvailableTools(List<ToolEntry> tools, EditorToolContext context = null)
        {
            if (!Measured(nameof(GetAvailableTools))) return;
            if (context == null) context = activeToolContext;
            tools.Clear();

            void AddToolEntry(Type tool, ToolEntry.Scope scope)
            {
                var meta = EditorToolUtility.GetMetaData(tool);
                var entry = new ToolEntry(meta, scope);
                if (meta.variantGroup != null)
                {
                    if (tools.Any(x => x.variantGroup == meta.variantGroup && x.componentTool == entry.componentTool))
                        return;
                    foreach (var variant in EditorToolUtility.GetEditorsForVariant(meta))
                        if (GetAvailableTool(variant, out var inst))
                            entry.tools.Add(inst);
                }
                else if (GetAvailableTool(meta, out var inst))
                {
                    entry.tools.Add(inst);
                }
                if (entry.tools.Any())
                    tools.Add(entry);
            }

            for (int i = (int)Tool.View; i < (int)Tool.Custom; ++i)
            {
                var tool = context.ResolveTool((Tool)i);
                if (tool != null)
                    AddToolEntry(tool, (ToolEntry.Scope)i);
            }
            foreach (var tool in context.GetAdditionalToolTypes())
                AddToolEntry(tool, ToolEntry.Scope.BuiltinAdditional);
            foreach (var global in EditorToolUtility.GetCustomEditorToolsForType(null))
                if (global.targetContext == null || global.targetContext == ToolManager.activeContextType)
                    AddToolEntry(global.editor, ToolEntry.Scope.CustomGlobal);
            foreach (var tool in instance.componentTools)
                if ((tool.typeAssociation.targetContext == null || tool.typeAssociation.targetContext == context.GetType())
                    && !tool.lockedInspector
                    && !tools.Any(entry => entry.tools.Any(x => x == tool.editor)))
                    AddToolEntry(tool.editorType, ToolEntry.Scope.Component);
        }

        internal static List<ToolEntry> OrderAvailableTools(List<ToolEntry> tools)
        {
            if (!Measured(nameof(OrderAvailableTools))) return new List<ToolEntry>();
            return tools.OrderBy(x => x.scope)
                .ThenBy(x => x.priority)
                .ThenBy(x => x.GetHashCode())
                .ToList();
        }
    }
}

namespace UnityEditor
{
    internal abstract partial class ManipulationTool<T> : EditorTools.EditorTool where T : EditorTools.EditorTool
    {
        protected ManipulationTool() { }
    }

    internal partial class NoneTool : EditorTools.EditorTool
    {
        public NoneTool() { }
        public override GUIContent toolbarIcon
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.NoneTool.toolbarIcon");
                    return default;
                }
                return GUIContent.none;
            }
        }
    }

    internal partial class ViewModeTool : EditorTools.EditorTool
    {
        public ViewModeTool() { }
        public override GUIContent toolbarIcon
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ViewModeTool.toolbarIcon");
                    return default;
                }
                return GUIContent.none;
            }
        }
    }

    internal partial class MoveTool : ManipulationTool<MoveTool>
    {
        public MoveTool() { }
        public override GUIContent toolbarIcon
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MoveTool.toolbarIcon");
                    return default;
                }
                return EditorGUIUtility.TrTextContentWithIcon("Move Tool", "Move Tool", "MoveTool");
            }
        }
        public override bool gridSnapEnabled
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MoveTool.gridSnapEnabled");
                    return default;
                }
                return Tools.pivotRotation == PivotRotation.Global;
            }
        }
    }

    internal partial class RotateTool : ManipulationTool<RotateTool>
    {
        public RotateTool() { }
        public override GUIContent toolbarIcon
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.RotateTool.toolbarIcon");
                    return default;
                }
                return EditorGUIUtility.TrTextContentWithIcon("Rotate Tool", "Rotate Tool", "RotateTool");
            }
        }
    }

    internal partial class ScaleTool : ManipulationTool<ScaleTool>
    {
        public ScaleTool() { }
        public override GUIContent toolbarIcon
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScaleTool.toolbarIcon");
                    return default;
                }
                return EditorGUIUtility.TrTextContentWithIcon("Scale Tool", "Scale Tool", "ScaleTool");
            }
        }
    }

    internal partial class RectTool : ManipulationTool<RectTool>
    {
        public RectTool() { }
        public override GUIContent toolbarIcon
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.RectTool.toolbarIcon");
                    return default;
                }
                return EditorGUIUtility.TrTextContentWithIcon("Rect Tool", "Rect Tool", "RectTool");
            }
        }
    }

    internal partial class TransformTool : ManipulationTool<TransformTool>
    {
        public TransformTool() { }
        public override GUIContent toolbarIcon
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TransformTool.toolbarIcon");
                    return default;
                }
                return EditorGUIUtility.TrTextContentWithIcon("Transform Tool", "Transform Tool", "TransformTool");
            }
        }
        public override bool gridSnapEnabled
        {
            get
            {
                if (!Compat.EditorToolsManagerMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TransformTool.gridSnapEnabled");
                    return default;
                }
                return Tools.pivotRotation == PivotRotation.Global;
            }
        }
    }
}
