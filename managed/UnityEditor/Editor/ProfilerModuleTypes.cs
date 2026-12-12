using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using Unbound.Runtime;
using Unity.Profiling;
using Unity.Profiling.Editor;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.UIElements;

namespace Unity.Profiling.Editor
{
    [Serializable]
    public readonly partial struct ProfilerCounterDescriptor
    {
        [SerializeField] readonly string m_Name;
        [SerializeField] readonly string m_CategoryName;

        public ProfilerCounterDescriptor(string name, ProfilerCategory category)
            : this(name, category.Name)
        {
        }

        public ProfilerCounterDescriptor(string name, string categoryName)
        {
            m_Name = name;
            m_CategoryName = categoryName;
        }

        public string Name => m_Name;
        public string CategoryName => m_CategoryName;

        public override string ToString() => $"{m_Name} ({m_CategoryName})";
    }

    public enum ProfilerModuleChartType
    {
        Line = 0,
        StackedTimeArea = 1,
        StackedArea = 2,
    }

    internal static partial class ProfilerModuleChartTypeExtensions
    {
        public static bool IsStackedChartType(this ProfilerModuleChartType chartType) =>
            chartType == ProfilerModuleChartType.StackedTimeArea ||
            chartType == ProfilerModuleChartType.StackedArea;
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public partial class ProfilerModuleMetadataAttribute : Attribute
    {
        public ProfilerModuleMetadataAttribute(string displayName)
        {
            DisplayName = displayName;
        }

        internal ProfilerModuleMetadataAttribute(string displayNameKey, Type localizationResourceType)
        {
            var resource = Activator.CreateInstance(localizationResourceType) as IResource;
            if (resource == null)
                throw new ArgumentException($"Resource type must implement {nameof(IResource)}.", "resourceType");
            DisplayName = resource.GetLocalizedString(displayNameKey);
        }

        public string DisplayName { get; }
        public string IconPath { get; set; } = "Profiler.Custom";

        internal partial interface IResource
        {
            string GetLocalizedString(string key);
        }
    }

    [Serializable]
    public abstract partial class ProfilerModule
    {
        internal const int k_UndefinedOrderIndex = int.MaxValue;
        // Mirrors ProfilerChart.k_MaximumSeriesCount (10) in Unity 6000.0 without depending on stub types.
        const int k_MaximumChartCounters = 10;

        ProfilerCounterDescriptor[] m_ChartCounters;
        ProfilerModuleChartType m_DefaultChartType;
        string[] m_AutoEnabledCategoryNames;
        ProfilerModuleViewController m_DetailsViewController;
        [SerializeField] string m_Identifier;
        [NonSerialized] bool m_Active;

        protected ProfilerModule(
            ProfilerCounterDescriptor[] chartCounters,
            ProfilerModuleChartType defaultChartType = ProfilerModuleChartType.Line,
            string[] autoEnabledCategoryNames = null)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.ctor");
                return;
            }
            m_ChartCounters = chartCounters;
            m_DefaultChartType = defaultChartType;
            if (autoEnabledCategoryNames == null || autoEnabledCategoryNames.Length == 0)
                autoEnabledCategoryNames = UniqueCategoryNamesInCounters(chartCounters);
            m_AutoEnabledCategoryNames = autoEnabledCategoryNames;
        }

        static string[] UniqueCategoryNamesInCounters(ProfilerCounterDescriptor[] counters)
        {
            if (counters == null || counters.Length == 0)
                return Array.Empty<string>();
            var seen = new HashSet<string>();
            var unique = new List<string>(counters.Length);
            for (int i = 0; i < counters.Length; i++)
            {
                string category = counters[i].CategoryName;
                if (seen.Add(category))
                    unique.Add(category);
            }
            return unique.ToArray();
        }

        public string DisplayName { get; private set; }
        internal string Identifier => m_Identifier;
        internal ProfilerCounterDescriptor[] ChartCounters
        {
            get => m_ChartCounters;
            private set => m_ChartCounters = value;
        }
        protected ProfilerWindow ProfilerWindow { get; private set; }
        private protected string IconPath { get; private set; }
        internal virtual ProfilerArea area => (ProfilerArea)(-1);

        internal bool active
        {
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            get
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.active");
                    return default;
                }
                return m_Active;
            }
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            set
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.active");
                    return;
                }
                if (value == active)
                    return;
                m_Active = value;
                ApplyActiveState();
                SaveActiveState();
            }
        }

        internal int orderIndex
        {
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            get
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.orderIndex");
                    return default;
                }
                return EditorPrefs.GetInt(orderIndexPreferenceKey, defaultOrderIndex);
            }
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            set
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.orderIndex");
                    return;
                }
                EditorPrefs.SetInt(orderIndexPreferenceKey, value);
            }
        }

        internal string WarningMsg { get; private protected set; }
        private protected virtual string activeStatePreferenceKey => $"ProfilerModule.{Identifier}.Active";
        private protected string orderIndexPreferenceKey => $"ProfilerModule.{Identifier}.OrderIndex";
        private protected virtual string legacyPreferenceKey => null;
        private protected virtual int defaultOrderIndex => k_UndefinedOrderIndex;
        private protected string[] GetAutoEnabledCategoryNames => m_AutoEnabledCategoryNames;

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        public virtual ProfilerModuleViewController CreateDetailsViewController()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.CreateDetailsViewController");
                return null;
            }
            return new StandardDetailsViewController(ProfilerWindow, ChartCounters);
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal static bool IsValidDisplayName(string displayName)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.IsValidDisplayName");
                return false;
            }
            return !string.IsNullOrWhiteSpace(displayName);
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal virtual void LegacyModuleInitialize()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.LegacyModuleInitialize");
                return;
            }
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void Initialize(InitializationArgs args)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.Initialize");
                return;
            }
            m_Identifier = args.Identifier;
            DisplayName = args.DisplayName;
            IconPath = args.IconPath;
            ProfilerWindow = args.ProfilerWindow;
            LegacyModuleInitialize();
            AssertIsValid();
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void AssertIsValid()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.AssertIsValid");
                return;
            }
            if (string.IsNullOrEmpty(Identifier))
                throw new InvalidOperationException("ProfilerModule requires a non-empty Identifier.");
            if (!IsValidDisplayName(DisplayName))
                throw new InvalidOperationException("ProfilerModule requires a valid DisplayName.");
            if (string.IsNullOrEmpty(IconPath))
                throw new InvalidOperationException("ProfilerModule requires a non-empty IconPath.");
            if (ProfilerWindow == null)
                throw new InvalidOperationException("ProfilerModule requires a non-null ProfilerWindow.");
            if (ChartCounters == null || ChartCounters.Length == 0)
                throw new InvalidOperationException("ProfilerModule cannot have no chart counters.");
            if (ChartCounters.Length > k_MaximumChartCounters)
                throw new InvalidOperationException($"ProfilerModule cannot have more than {k_MaximumChartCounters} chart counters.");
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        private protected virtual void OnSelected()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.OnSelected");
                return;
            }
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        private protected virtual void OnDeselected()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.OnDeselected");
                return;
            }
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal VisualElement CreateDetailsView()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.CreateDetailsView");
                return null;
            }
            OnSelected();
            if (m_DetailsViewController != null)
                throw new InvalidOperationException("Cannot create details view when one is already open.");
            m_DetailsViewController = CreateDetailsViewController();
            if (m_DetailsViewController == null)
                throw new InvalidOperationException("CreateDetailsViewController returned null.");
            return m_DetailsViewController.View;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void CloseDetailsView()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.CloseDetailsView");
                return;
            }
            OnDeselected();
            if (m_DetailsViewController != null)
            {
                m_DetailsViewController.Dispose();
                m_DetailsViewController = null;
            }
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        private protected virtual void ApplyActiveState()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.ApplyActiveState");
                return;
            }
            if (ProfilerWindow == null)
                throw new NullReferenceException("ProfilerWindow is null.");
            if (GetAutoEnabledCategoryNames == null)
                throw new NullReferenceException("AutoEnabledCategoryNames is null.");
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        private protected virtual bool ReadActiveState()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.ReadActiveState");
                return default;
            }
            return EditorPrefs.GetBool(activeStatePreferenceKey, true);
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        private protected virtual void SaveActiveState()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.SaveActiveState");
                return;
            }
            EditorPrefs.SetBool(activeStatePreferenceKey, active);
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        private protected virtual void DeleteActiveState()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.DeleteActiveState");
                return;
            }
            EditorPrefs.DeleteKey(activeStatePreferenceKey);
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal float GetMinimumChartHeight()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.GetMinimumChartHeight");
                return default;
            }
            throw new NullReferenceException("ProfilerModule chart has not been initialized.");
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void ToggleActive()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.ToggleActive");
                return;
            }
            active = !active;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void ResetToDefaultPreferences()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.ResetToDefaultPreferences");
                return;
            }
            DeleteAllPreferences();
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void DeleteAllPreferences()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.DeleteAllPreferences");
                return;
            }
            DeleteActiveState();
            EditorPrefs.DeleteKey(orderIndexPreferenceKey);
            throw new NullReferenceException("ProfilerModule chart has not been initialized.");
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void InternalSetChartCounters(ProfilerCounterDescriptor[] chartCounters)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.InternalSetChartCounters");
                return;
            }
            m_ChartCounters = chartCounters;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void InternalSetAutoEnabledCategoryNames(string[] autoEnabledCategoryNames)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.InternalSetAutoEnabledCategoryNames");
                return;
            }
            m_AutoEnabledCategoryNames = autoEnabledCategoryNames;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        private protected void SetName(string name)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.SetName");
                return;
            }
            DisplayName = name;
        }

        internal readonly partial struct InitializationArgs
        {
            public InitializationArgs(string identifier, string name, string iconPath, ProfilerWindow profilerWindow)
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModule.InitializationArgs.ctor");
                    Identifier = default;
                    DisplayName = default;
                    IconPath = default;
                    ProfilerWindow = default;
                    return;
                }
                Identifier = identifier;
                DisplayName = name;
                IconPath = iconPath;
                ProfilerWindow = profilerWindow;
            }

            public string Identifier { get; }
            public string DisplayName { get; }
            public string IconPath { get; }
            public ProfilerWindow ProfilerWindow { get; }
        }

        internal partial class LocalizationResource : ProfilerModuleMetadataAttribute.IResource
        {
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            string ProfilerModuleMetadataAttribute.IResource.GetLocalizedString(string key) =>
                LocalizationDatabase.GetLocalizedString(key);
        }
    }

    internal static partial class ProfilerModuleTypeValidator
    {
        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        public static bool IsValidModuleTypeDefinition(
            Type moduleType,
            out ProfilerModuleMetadataAttribute moduleMetadata,
            out string errorDescription)
        {
            moduleMetadata = null;
            errorDescription = null;
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModuleTypeValidator.IsValidModuleTypeDefinition");
                return false;
            }
            if (moduleType == null || moduleType.IsAbstract)
                return false;
            if (moduleType.FullName == "UnityEditor.Profiling.DynamicProfilerModule" && moduleType.Assembly == typeof(ProfilerModule).Assembly)
                return false;
            moduleMetadata = moduleType.GetCustomAttribute<ProfilerModuleMetadataAttribute>(false);
            if (moduleMetadata == null)
            {
                errorDescription = $"Type {moduleType.Name} is missing {nameof(ProfilerModuleMetadataAttribute)}.";
                return false;
            }
            if (!ProfilerModule.IsValidDisplayName(moduleMetadata.DisplayName))
            {
                errorDescription = $"Type {moduleType.Name} has an invalid display name.";
                return false;
            }
            return true;
        }
    }

    public abstract partial class ProfilerModuleViewController : IDisposable
    {
        VisualElement m_View;

        protected ProfilerModuleViewController(ProfilerWindow profilerWindow)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModuleViewController.ctor");
                return;
            }
            ProfilerWindow = profilerWindow;
        }

        public bool Disposed { get; private set; }

        internal VisualElement View
        {
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            get
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModuleViewController.View");
                    return null;
                }
                return m_View ??= CreateView();
            }
        }

        protected ProfilerWindow ProfilerWindow { get; }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        public void Dispose()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModuleViewController.Dispose");
                return;
            }
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected abstract VisualElement CreateView();

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        protected virtual void Dispose(bool disposing)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.ProfilerModuleViewController.Dispose");
                return;
            }
            if (Disposed)
                return;
            if (disposing)
                m_View?.RemoveFromHierarchy();
            Disposed = true;
        }
    }

    internal partial class StandardDetailsViewController : ProfilerModuleViewController
    {
        readonly ProfilerCounterDescriptor[] m_Counters;

        public StandardDetailsViewController(ProfilerWindow profilerWindow, ProfilerCounterDescriptor[] counters)
            : base(profilerWindow)
        {
            m_Counters = counters;
        }

        [Unbound.Stub]
        protected override VisualElement CreateView()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.StandardDetailsViewController.CreateView");
                return null;
            }
            if (ProfilerWindow == null)
                throw new NullReferenceException("ProfilerWindow is null.");
            Stubs.NotImplemented("Unity.Profiling.Editor.StandardDetailsViewController.CreateView");
            return null;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        protected override void Dispose(bool disposing)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("Unity.Profiling.Editor.StandardDetailsViewController.Dispose");
                return;
            }
            if (!disposing)
                return;
            if (ProfilerWindow == null)
                throw new NullReferenceException("ProfilerWindow is null.");
            base.Dispose(disposing);
        }
    }
}

namespace UnityEditorInternal
{
    internal partial interface IProfilerWindowController
    {
        ProfilerModule GetProfilerModuleByType(Type T);
        long selectedFrameIndex { get; set; }
    }
}

namespace UnityEditor
{
    [EditorWindowTitle(title = "Profiler", icon = "UnityEditor.ProfilerWindow")]
    public sealed partial class ProfilerWindow : EditorWindow, IProfilerWindowController
    {
        long m_SelectedFrameIndex = -1;
        List<ProfilerModule> m_Modules;

        internal ProfilerWindow()
        {
            if (!Compat.ProfilerViewMeasured)
                Stubs.NotImplemented("UnityEditor.ProfilerWindow.ctor");
        }

        void OnEnable()
        {
            if (Compat.ProfilerViewMeasured)
            {
                titleContent = GetLocalizedTitleContent();
                minSize = new Vector2(900f, 216f);
            }
        }

        public long selectedFrameIndex
        {
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            get
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ProfilerWindow.selectedFrameIndex");
                    return default;
                }
                return m_SelectedFrameIndex;
            }
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            set
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ProfilerWindow.selectedFrameIndex");
                    return;
                }
                if (value < 0 || value < firstAvailableFrameIndex || value > lastAvailableFrameIndex)
                    throw new ArgumentOutOfRangeException(nameof(value), "Selected frame index is out of range.");
                m_SelectedFrameIndex = value;
            }
        }

        public long firstAvailableFrameIndex
        {
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            get
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ProfilerWindow.firstAvailableFrameIndex");
                    return default;
                }
                return -1L;
            }
        }

        public long lastAvailableFrameIndex
        {
            [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
            get
            {
                if (!Compat.ProfilerViewMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ProfilerWindow.lastAvailableFrameIndex");
                    return default;
                }
                return -1L;
            }
        }

        long IProfilerWindowController.selectedFrameIndex
        {
            get => selectedFrameIndex;
            set => selectedFrameIndex = value;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal int GetActiveVisibleFrameIndex()
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ProfilerWindow.GetActiveVisibleFrameIndex");
                return default;
            }
            return (int)m_SelectedFrameIndex;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal void SetActiveVisibleFrameIndex(int frame)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ProfilerWindow.SetActiveVisibleFrameIndex");
                return;
            }
            if (frame != -1 && (frame < firstAvailableFrameIndex || frame > lastAvailableFrameIndex))
                throw new ArgumentOutOfRangeException(nameof(frame), "Frame index is out of range.");
            m_SelectedFrameIndex = frame;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal ProfilerModule GetProfilerModuleByType(Type type)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ProfilerWindow.GetProfilerModuleByType");
                return null;
            }
            if (type.IsAbstract)
                throw new ArgumentException($"Unable to find ProfilerModule of abstract type {type}.");
            EnsureModulesInitialized();
            for (int i = 0; i < m_Modules.Count; i++)
            {
                if (m_Modules[i].GetType() == type)
                    return m_Modules[i];
            }
            throw new ArgumentException($"Unable to find ProfilerModule of type {type}.");
        }

        ProfilerModule IProfilerWindowController.GetProfilerModuleByType(Type T) => GetProfilerModuleByType(T);

        void EnsureModulesInitialized()
        {
            if (m_Modules != null)
                return;
            m_Modules = new List<ProfilerModule>();
            var derived = TypeCache.GetTypesDerivedFrom<ProfilerModule>();
            for (int i = 0; i < derived.Count; i++)
            {
                var t = derived[i];
                if (t.IsGenericTypeDefinition)
                    continue;
                if (!ProfilerModuleTypeValidator.IsValidModuleTypeDefinition(t, out var metadata, out _))
                    continue;
                if (t.GetConstructor(Type.EmptyTypes) == null)
                    continue;
                try
                {
                    var module = (ProfilerModule)Activator.CreateInstance(t);
                    module.Initialize(new ProfilerModule.InitializationArgs(t.AssemblyQualifiedName, metadata.DisplayName, metadata.IconPath, this));
                    m_Modules.Add(module);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"Failed to initialize ProfilerModule {t.FullName}: {ex.Message}");
                }
            }
        }
    }
}

namespace UnityEditor.Profiling
{
    public partial interface IProfilerFrameTimeViewSampleSelectionController
    {
        bool SetSelection(ProfilerTimeSampleSelection selection);
        void ClearSelection();
        ProfilerTimeSampleSelection selection { get; }
        string sampleNameSearchFilter { get; set; }
        int focusedThreadIndex { get; set; }
        event Action<IProfilerFrameTimeViewSampleSelectionController, ProfilerTimeSampleSelection> selectionChanged;
    }

    internal partial interface IProfilerFrameTimeViewSampleSelectionControllerInternal
    {
        int FindMarkerPathAndRawSampleIndexToFirstMatchingSampleInCurrentView(int frameIndex, int threadIndex, string sampleName, out List<int> markerIdPath, string markerNamePath = null);
        int FindMarkerPathAndRawSampleIndexToFirstMatchingSampleInCurrentView(int frameIndex, int threadIndex, ref string sampleName, ref List<int> markerIdPath, int sampleMarkerId);
        void SetSelectionWithoutIntegrityChecks(ProfilerTimeSampleSelection selectionToSet, List<int> markerIdPath);
        int GetActiveVisibleFrameIndexOrLatestFrameForSettingTheSelection();
    }

    public static partial class ProfilerEditorUtility
    {
        // Mirrors FrameDataView.invalidMarkerId and FrameDataView.invalidOrCurrentFrameIndex (-1).
        const int k_InvalidMarkerId = -1;
        const int k_InvalidOrCurrentFrameIndex = -1;

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal static int GetActiveVisibleFrameIndex(this IProfilerWindowController controller)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Profiling.ProfilerEditorUtility.GetActiveVisibleFrameIndex");
                return default;
            }
            return (int)controller.selectedFrameIndex;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal static void SetActiveVisibleFrameIndex(this IProfilerWindowController controller, int frame)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Profiling.ProfilerEditorUtility.SetActiveVisibleFrameIndex");
                return;
            }
            controller.selectedFrameIndex = frame;
        }

        [Unbound.ImplementedIn(Compat.ProfilerViewFamily)]
        internal static T GetProfilerModuleByType<T>(this IProfilerWindowController controller) where T : ProfilerModule
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Profiling.ProfilerEditorUtility.GetProfilerModuleByType");
                return null;
            }
            return controller.GetProfilerModuleByType(typeof(T)) as T;
        }

        static int ValidateFrameAndThreadSelection(
            long frameIndex,
            string threadGroupName,
            string threadName,
            ref ulong threadId)
        {
            if (string.IsNullOrEmpty(threadName))
                throw new ArgumentException("Thread name cannot be null or empty.", nameof(threadName));
            if (ProfilerDriver.firstFrameIndex == FrameDataView.invalidOrCurrentFrameIndex)
                throw new Exception("No frame data is loaded, so there's no data to select from.");
            if (frameIndex > ProfilerDriver.lastFrameIndex || frameIndex < ProfilerDriver.firstFrameIndex)
                throw new ArgumentOutOfRangeException(nameof(frameIndex), "Frame index is out of range.");
            int threadIndex = ProfilerTimeSampleSelection.GetThreadIndex((int)frameIndex, threadGroupName, threadName, threadId);
            if (threadIndex == FrameDataView.invalidThreadIndex)
                throw new ArgumentException($"A Thread named: \"{threadName}\" in group: \"{threadGroupName}\" could not be found in frame {frameIndex}.");
            return threadIndex;
        }

        [Unbound.Stub]
        public static bool SetSelection(
            this IProfilerFrameTimeViewSampleSelectionController controller,
            long frameIndex,
            string threadGroupName,
            string threadName,
            string sampleName,
            string markerNamePath = null,
            ulong threadId = 0UL)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Profiling.ProfilerEditorUtility.SetSelection");
                return false;
            }
            if (controller is not IProfilerFrameTimeViewSampleSelectionControllerInternal internalController)
                throw new ArgumentNullException(nameof(controller));
            if (string.IsNullOrEmpty(sampleName))
                throw new ArgumentException("Sample name cannot be null or empty.", nameof(sampleName));
            int threadIndex = ValidateFrameAndThreadSelection(frameIndex, threadGroupName, threadName, ref threadId);
            int rawSampleIndex = internalController.FindMarkerPathAndRawSampleIndexToFirstMatchingSampleInCurrentView(
                (int)frameIndex, threadIndex, sampleName, out var markerIdPath, markerNamePath);
            if (rawSampleIndex < 0)
                return false;
            var sel = new ProfilerTimeSampleSelection(frameIndex, threadGroupName, threadName, threadId, rawSampleIndex, sampleName);
            sel.frameIndexIsSafe = true;
            internalController.SetSelectionWithoutIntegrityChecks(sel, markerIdPath);
            return true;
        }

        [Unbound.Stub]
        public static bool SetSelection(
            this IProfilerFrameTimeViewSampleSelectionController controller,
            long frameIndex,
            string threadGroupName,
            string threadName,
            int sampleMarkerId,
            List<int> markerIdPath = null,
            ulong threadId = 0UL)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Profiling.ProfilerEditorUtility.SetSelection");
                return false;
            }
            if (controller is not IProfilerFrameTimeViewSampleSelectionControllerInternal internalController)
                throw new ArgumentNullException(nameof(controller));
            if (sampleMarkerId == k_InvalidMarkerId)
                throw new ArgumentException("Sample marker ID cannot be invalid.", nameof(sampleMarkerId));
            int threadIndex = ValidateFrameAndThreadSelection(frameIndex, threadGroupName, threadName, ref threadId);
            string sampleName = null;
            var path = markerIdPath;
            int rawSampleIndex = internalController.FindMarkerPathAndRawSampleIndexToFirstMatchingSampleInCurrentView(
                (int)frameIndex, threadIndex, ref sampleName, ref path, sampleMarkerId);
            if (rawSampleIndex < 0)
                return false;
            var sel = new ProfilerTimeSampleSelection(frameIndex, threadGroupName, threadName, threadId, rawSampleIndex, sampleName);
            sel.frameIndexIsSafe = true;
            internalController.SetSelectionWithoutIntegrityChecks(sel, path);
            return true;
        }

        [Unbound.Stub]
        public static bool SetSelection(
            this IProfilerFrameTimeViewSampleSelectionController controller,
            string markerNameOrMarkerNamePath,
            long frameIndex = -1L,
            string threadGroupName = "",
            string threadName = "Main Thread",
            ulong threadId = 0UL)
        {
            if (!Compat.ProfilerViewMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Profiling.ProfilerEditorUtility.SetSelection");
                return false;
            }
            if (controller is not IProfilerFrameTimeViewSampleSelectionControllerInternal internalController)
                throw new ArgumentNullException(nameof(controller));
            if (string.IsNullOrEmpty(markerNameOrMarkerNamePath))
                throw new ArgumentException("Marker name or path cannot be null or empty.", nameof(markerNameOrMarkerNamePath));
            long targetFrame = frameIndex == k_InvalidOrCurrentFrameIndex
                ? internalController.GetActiveVisibleFrameIndexOrLatestFrameForSettingTheSelection()
                : frameIndex;
            int threadIndex = ValidateFrameAndThreadSelection(targetFrame, threadGroupName, threadName, ref threadId);
            int slash = markerNameOrMarkerNamePath.LastIndexOf('/');
            string sampleName = slash >= 0 ? markerNameOrMarkerNamePath.Substring(slash + 1) : markerNameOrMarkerNamePath;
            string markerNamePath = slash >= 0 ? markerNameOrMarkerNamePath : null;
            int rawSampleIndex = internalController.FindMarkerPathAndRawSampleIndexToFirstMatchingSampleInCurrentView(
                (int)targetFrame, threadIndex, sampleName, out var markerIdPath, markerNamePath);
            if (rawSampleIndex < 0)
                return false;
            var sel = new ProfilerTimeSampleSelection(targetFrame, threadGroupName, threadName, threadId, rawSampleIndex, sampleName);
            sel.frameIndexIsSafe = true;
            internalController.SetSelectionWithoutIntegrityChecks(sel, markerIdPath);
            return true;
        }
    }

    [Serializable]
    public sealed partial class ProfilerTimeSampleSelection
    {
        [field: SerializeField]
        public long frameIndex { get; private set; }

        [NonSerialized]
        internal bool frameIndexIsSafe;

        internal long safeFrameIndex => frameIndexIsSafe ? frameIndex : -1;

        [field: SerializeField]
        public string threadGroupName { get; private set; }

        [field: SerializeField]
        public string threadName { get; private set; }

        [field: SerializeField]
        public ulong threadId { get; private set; }

        [field: SerializeField]
        public string sampleDisplayName { get; private set; }

        [field: SerializeField]
        internal string legacyMarkerPath { get; private set; }

        [SerializeField]
        List<string> m_MarkerNamePath;

        public ReadOnlyCollection<string> markerNamePath => m_MarkerNamePath?.AsReadOnly();

        [SerializeField]
        List<int> m_MarkerIdPath;

        internal ReadOnlyCollection<int> markerIdPath => m_MarkerIdPath?.AsReadOnly();

        [field: SerializeField]
        public int markerPathDepth { get; private set; }

        [SerializeField]
        List<int> m_RawSampleIndices;

        public ReadOnlyCollection<int> rawSampleIndices => m_RawSampleIndices?.AsReadOnly();

        public int rawSampleIndex => m_RawSampleIndices != null && m_RawSampleIndices.Count > 0 ? m_RawSampleIndices[0] : -1;

        public ProfilerTimeSampleSelection(long frameIndex, string threadGroupName, string threadName, ulong threadId, int rawSampleIndex, string sampleName = null)
        {
            if (frameIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(frameIndex), "Frame index must be non-negative.");
            if (threadName == null)
                throw new ArgumentNullException(nameof(threadName));
            if (threadName.Length == 0)
                throw new ArgumentException("Thread name cannot be empty.", nameof(threadName));
            if (rawSampleIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(rawSampleIndex), "Sample index must be non-negative.");

            this.frameIndex = frameIndex;
            this.threadGroupName = threadGroupName ?? string.Empty;
            this.threadName = threadName;
            this.threadId = threadId;
            m_RawSampleIndices = new List<int>(1) { rawSampleIndex };
            sampleDisplayName = sampleName;
        }

        public ProfilerTimeSampleSelection(long frameIndex, string threadGroupName, string threadName, ulong threadId, IList<int> rawSampleIndices, string sampleName = null)
        {
            if (frameIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(frameIndex), "Frame index must be non-negative.");
            if (threadName == null)
                throw new ArgumentNullException(nameof(threadName));
            if (threadName.Length == 0)
                throw new ArgumentException("Thread name cannot be empty.", nameof(threadName));
            if (rawSampleIndices == null)
                throw new ArgumentNullException(nameof(rawSampleIndices));
            if (rawSampleIndices.Count == 0)
                throw new ArgumentException("rawSampleIndices must contain at least one index.", nameof(rawSampleIndices));

            var copy = new List<int>(rawSampleIndices.Count);
            for (int i = 0; i < rawSampleIndices.Count; i++)
            {
                int idx = rawSampleIndices[i];
                if (idx < 0)
                    throw new ArgumentOutOfRangeException(nameof(rawSampleIndices), "Sample indices must be non-negative.");
                copy.Add(idx);
            }

            this.frameIndex = frameIndex;
            this.threadGroupName = threadGroupName ?? string.Empty;
            this.threadName = threadName;
            this.threadId = threadId;
            m_RawSampleIndices = copy;
            sampleDisplayName = sampleName;
        }

        public ProfilerTimeSampleSelection(ProfilerTimeSampleSelection selection)
        {
            if (selection == null) throw new ArgumentNullException(nameof(selection));

            frameIndex = selection.frameIndex;
            frameIndexIsSafe = false;
            threadGroupName = selection.threadGroupName;
            threadName = selection.threadName;
            threadId = selection.threadId;
            sampleDisplayName = selection.sampleDisplayName;
            legacyMarkerPath = selection.legacyMarkerPath;
            m_MarkerNamePath = selection.m_MarkerNamePath != null ? new List<string>(selection.m_MarkerNamePath) : null;
            m_MarkerIdPath = selection.m_MarkerIdPath != null ? new List<int>(selection.m_MarkerIdPath) : null;
            int nameDepth = m_MarkerNamePath?.Count ?? 0;
            int idDepth = m_MarkerIdPath?.Count ?? 0;
            if (nameDepth != idDepth)
                throw new ArgumentException("Marker name path and marker ID path must have the same length.");
            markerPathDepth = nameDepth;
            m_RawSampleIndices = selection.m_RawSampleIndices != null ? new List<int>(selection.m_RawSampleIndices) : null;
        }
    }
}
