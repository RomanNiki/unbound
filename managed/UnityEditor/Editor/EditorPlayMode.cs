using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

// These subscriptions stay idle during ordinary Play-mode frames. Operations that would
// publish their payloads retain their own unsupported diagnostics until implemented.
#pragma warning disable CS0067
namespace UnityEditor
{
    [AttributeUsage(AttributeTargets.Class)]
    internal partial class UIFrameworkAttribute : Attribute
    {
        public UIFrameworkAttribute(UIFrameworkUsage frameworkUsage) { this.frameworkUsage = frameworkUsage; }
        public UIFrameworkUsage frameworkUsage { get; private set; }
    }
    internal enum UIFrameworkUsage { AutoDetected = 0, IMGUI = 1, UITK = 2, Mixed = 3, Excluded = 4 }

    public sealed partial class PrefabUtility
    {
        public static event Action<GameObject> prefabInstanceReverting;
    }
    public static partial class Lightmapping
    {
        public static event Action bakeStarted;
        public static event Action bakeCompleted;
        public static event Action bakeCancelled;
        public static event Action lightingDataCleared;
        public static event Action lightingDataUpdated;
        public static event Action lightingDataAssetCleared;
    }
    public static partial class ClipboardUtility
    {
        public static event Action<GameObject[]> pastedGameObjects;
        public static event Action<GameObject[]> duplicatedGameObjects;
    }
    [ExcludeFromPreset]
    internal partial class PrefabImporter : AssetImporter { public PrefabImporter() { } }
    public sealed partial class ShaderImporter : AssetImporter { public ShaderImporter() { } }
    internal sealed partial class ShaderIncludeImporter : AssetImporter { public ShaderIncludeImporter() { } }
    internal partial interface IPropertyView { }
    public partial interface IHasCustomMenu
    {
        void AddItemsToMenu(GenericMenu menu);
    }
    internal partial class EditorDragging
    {
        readonly IPropertyView m_InspectorWindow;

        public EditorDragging(IPropertyView inspectorWindow)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorDragging.ctor");
                return;
            }
            m_InspectorWindow = inspectorWindow;
        }
    }

    internal partial class PropertyEditor : EditorWindow, IPropertyView, IHasCustomMenu
    {
        [SerializeField] protected InspectorMode m_InspectorMode;
        protected ActiveEditorTracker m_Tracker;
        readonly EditorDragging m_EditorDragging;

        public EditorDragging editorDragging
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.PropertyEditor.editorDragging");
                    return default;
                }
                return m_EditorDragging;
            }
        }

        internal PropertyEditor()
        {
            if (Compat.DefaultConstructorStateMeasured)
            {
                m_EditorDragging = new EditorDragging(this);
                minSize = new Vector2(Compat.PropertyEditorMinimumWidth, minSize.y);
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        protected virtual void CreateTracker()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PropertyEditor.CreateTracker");
                return;
            }
            if (m_Tracker != null)
                return;
            m_Tracker = new ActiveEditorTracker { inspectorMode = InspectorMode.Normal };
        }

        [global::Unbound.Stub]
        protected virtual void OnEnable() => Stubs.NotImplemented("UnityEditor.PropertyEditor.OnEnable");

        [global::Unbound.Stub]
        protected virtual void OnDisable() => Stubs.NotImplemented("UnityEditor.PropertyEditor.OnDisable");

        [Unbound.ImplementedIn("6000.0")]
        protected virtual void OnDestroy()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PropertyEditor.OnDestroy");
                return;
            }
            if (m_Tracker != null)
            {
                var trackerToDestroy = m_Tracker;
                m_Tracker = null;
                trackerToDestroy.Destroy();
            }
        }

        [global::Unbound.Stub] public virtual void AddItemsToMenu(GenericMenu menu) { Stubs.NotImplemented("UnityEditor.PropertyEditor.AddItemsToMenu"); }

        public InspectorMode inspectorMode
        {
            [global::Unbound.Stub] get { Stubs.NotImplemented("UnityEditor.PropertyEditor.inspectorMode"); return default; }
            [global::Unbound.Stub] set { Stubs.NotImplemented("UnityEditor.PropertyEditor.inspectorMode"); }
        }
    }
    [EditorWindowTitle(title = "Inspector", useTypeNameAsIconName = true)]
    internal partial class InspectorWindow : PropertyEditor, IPropertyView, IHasCustomMenu
    {
        static readonly List<InspectorWindow> m_AllInspectors = new List<InspectorWindow>();

        internal static void ClearDomainState() => m_AllInspectors.Clear();

        static void PruneDestroyedInspectors()
        {
            int write = 0;
            for (int i = 0; i < m_AllInspectors.Count; i++)
            {
                var inspector = m_AllInspectors[i];
                if (inspector != null)
                    m_AllInspectors[write++] = inspector;
            }
            if (write < m_AllInspectors.Count)
                m_AllInspectors.RemoveRange(write, m_AllInspectors.Count - write);
        }

        public bool isVisible
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.InspectorWindow.isVisible");
                    return default;
                }
                return m_Parent.actualView == this;
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        internal void Awake()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.Awake");
                return;
            }
            AddInspectorWindow(this);
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnEnable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.OnEnable");
                return;
            }
            antiAliasing = 4;
            titleContent = GetLocalizedTitleContent();
            AddInspectorWindow(this);
            CreateTracker();
            var dmc = GetDataModeController_Internal();
            if (dmc != null && m_Tracker != null)
                m_Tracker.dataMode = dmc.dataMode;
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnDisable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.OnDisable");
                return;
            }
            RemoveInspectorWindow(this);
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnDestroy()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.OnDestroy");
                return;
            }
            if (m_Tracker != null && !m_Tracker.Equals(ActiveEditorTracker.sharedTracker))
            {
                var trackerToDestroy = m_Tracker;
                m_Tracker = null;
                trackerToDestroy.Destroy();
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void CreateTracker()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.CreateTracker");
                return;
            }
            if (m_Tracker != null)
            {
                m_Tracker.inspectorMode = m_InspectorMode;
                return;
            }
            PruneDestroyedInspectors();
            bool sharedInUse = false;
            for (int i = 0; i < m_AllInspectors.Count; i++)
            {
                var inspector = m_AllInspectors[i];
                if (inspector != null && inspector.m_Tracker != null && inspector.m_Tracker.Equals(ActiveEditorTracker.sharedTracker))
                {
                    sharedInUse = true;
                    break;
                }
            }
            m_Tracker = sharedInUse ? new ActiveEditorTracker() : ActiveEditorTracker.sharedTracker;
            m_Tracker.inspectorMode = m_InspectorMode;
            m_Tracker.RebuildIfNecessary();
        }

        [Unbound.ImplementedIn("6000.0")]
        internal static bool AddInspectorWindow(InspectorWindow window)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.AddInspectorWindow");
                return default;
            }
            PruneDestroyedInspectors();
            if (m_AllInspectors.Contains(window))
                return false;
            m_AllInspectors.Add(window);
            return true;
        }

        [Unbound.ImplementedIn("6000.0")]
        internal static void RemoveInspectorWindow(InspectorWindow window)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.RemoveInspectorWindow");
                return;
            }
            m_AllInspectors.Remove(window);
        }

        [Unbound.ImplementedIn("6000.0")]
        internal static List<InspectorWindow> GetInspectors()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.GetInspectors");
                return new List<InspectorWindow>();
            }
            PruneDestroyedInspectors();
            return m_AllInspectors;
        }

        [Unbound.ImplementedIn("6000.0")]
        internal static InspectorWindow[] GetAllInspectorWindows()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.GetAllInspectorWindows");
                return Array.Empty<InspectorWindow>();
            }
            PruneDestroyedInspectors();
            return m_AllInspectors.ToArray();
        }

        // EditorWindow.Repaint has no drawing work while this host runs a game.
        internal static void RepaintAllInspectors() { }

        public bool isLocked
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get
            {
                if (!Compat.SceneViewHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.InspectorWindow.isLocked");
                    return default;
                }
                CreateTracker();
                return m_Tracker != null && m_Tracker.isLocked;
            }
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            set
            {
                if (!Compat.SceneViewHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.InspectorWindow.isLocked");
                    return;
                }
                CreateTracker();
                if (m_Tracker != null)
                    m_Tracker.isLocked = value;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal static void RefreshInspectors()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.InspectorWindow.RefreshInspectors");
                return;
            }
            PruneDestroyedInspectors();
            for (int i = 0; i < m_AllInspectors.Count; i++)
            {
                var insp = m_AllInspectors[i];
                if (insp == null) continue;
                insp.CreateTracker();
                insp.m_Tracker?.ForceRebuild();
            }
        }

        [global::Unbound.Stub] public override void AddItemsToMenu(GenericMenu menu) { Stubs.NotImplemented("UnityEditor.InspectorWindow.AddItemsToMenu"); }
    }
    [UIFramework(UIFrameworkUsage.IMGUI)]
    internal partial class SpriteUtilityWindow : EditorWindow
    {
        static Func<Object, bool> s_ShowSpriteEditor;
        static Func<bool> s_ShowSpriteEditorNoArg;
        static Action s_ApplySpriteEditorWindow;

        [Obsolete("Use SpriteUtility.SetShowSpriteEditorWindowWithObject instead")]
        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        internal static void SetShowSpriteEditorWindow(Func<bool> spriteEditorWindow)
        {
            if (!Compat.EditorSpriteUtilsMeasured) { Stubs.NotImplemented("UnityEditor.SpriteUtilityWindow.SetShowSpriteEditorWindow"); return; }
            if (spriteEditorWindow != null)
            {
                s_ShowSpriteEditor = null;
                s_ShowSpriteEditorNoArg = spriteEditorWindow;
            }
        }

        internal static void SetShowSpriteEditorWindowWithObject(Func<Object, bool> spriteEditorWindow)
        {
            if (spriteEditorWindow != null)
            {
                s_ShowSpriteEditorNoArg = null;
                s_ShowSpriteEditor = spriteEditorWindow;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        internal static void SetApplySpriteEditorWindow(Action action)
        {
            if (!Compat.EditorSpriteUtilsMeasured) { Stubs.NotImplemented("UnityEditor.SpriteUtilityWindow.SetApplySpriteEditorWindow"); return; }
            s_ApplySpriteEditorWindow = action;
        }

        internal static bool ShowSpriteEditorWindow(Object obj = null) =>
            s_ShowSpriteEditor != null
                ? s_ShowSpriteEditor(obj != null ? obj : Selection.activeObject)
                : (s_ShowSpriteEditorNoArg?.Invoke() ?? false);

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        internal static void ApplySpriteEditorWindow()
        {
            if (!Compat.EditorSpriteUtilsMeasured) { Stubs.NotImplemented("UnityEditor.SpriteUtilityWindow.ApplySpriteEditorWindow"); return; }
            s_ApplySpriteEditorWindow?.Invoke();
        }
    }
}
namespace UnityEditor.SceneManagement
{
    public sealed partial class PrefabStage
    {
        public static event Action<PrefabStage> prefabStageOpened;
        public static event Action<PrefabStage> prefabStageClosing;
        /// <summary>A Prefab stage saving its prefab, before and after: PrefabStage saving is not
        /// implemented yet, so nothing raises them; handlers are kept.</summary>
        public static event Action<GameObject> prefabSaving;
        public static event Action<GameObject> prefabSaved;
    }
}
namespace UnityEditor.PackageManager
{
    /// <summary>The Package Manager's registration events: raised when a resolution adds, removes
    /// or changes the project's packages (the Scripting API, 6000.0). A session's packages are
    /// resolved once, before its scripts load, so nothing raises them while it runs; handlers
    /// (Burst's and the Input System's, for two) are kept.</summary>
    public static partial class Events
    {
        public static event Action<PackageRegistrationEventArgs> registeringPackages;
        public static event Action<PackageRegistrationEventArgs> registeredPackages;
    }
    /// <summary>What a package registration event tells: the packages added, removed and
    /// changed (as they were and as they are), each list read-only and in step with the
    /// Scripting API's description. Unbound resolves a session's packages before its scripts
    /// load and raises no such event, so it makes none of these itself.</summary>
    public partial class PackageRegistrationEventArgs
    {
        static readonly System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo> s_None =
            new System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo>(new PackageInfo[0]);

        private PackageRegistrationEventArgs() { }

        internal PackageRegistrationEventArgs(IList<PackageInfo> added, IList<PackageInfo> removed, IList<PackageInfo> changedFrom, IList<PackageInfo> changedTo)
        {
            if (added != null) this.added = new System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo>(added);
            if (removed != null) this.removed = new System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo>(removed);
            if (changedFrom != null) this.changedFrom = new System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo>(changedFrom);
            if (changedTo != null) this.changedTo = new System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo>(changedTo);
        }

        public System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo> added { get; private set; } = s_None;

        public System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo> removed { get; private set; } = s_None;

        public System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo> changedFrom { get; private set; } = s_None;

        public System.Collections.ObjectModel.ReadOnlyCollection<PackageInfo> changedTo { get; private set; } = s_None;
    }
}
namespace UnityEditor.AI
{
    public static partial class NavMeshEditorHelpers
    {
        internal static event Action<int> agentTypeSettingsClicked;
        internal static event Action areaSettingsClicked;
        internal static event Action<int, int> agentRejectedDebugInfoRequestsCountChanged;
        internal static event Action agentDebugRequestsPending;
        internal static event Action agentDebugRequestsProcessed;
    }
}
namespace UnityEditorInternal
{
    [ExcludeFromObjectFactory]
    internal abstract partial class ProjectSettingsBase : Object
    {
        protected ProjectSettingsBase()
        {
            if (Compat.UncreatedObjectWrappersMeasured && !ObjectConstruction.TakeBacking(this)) MarkUncreated();
        }
    }
}
#pragma warning restore CS0067
