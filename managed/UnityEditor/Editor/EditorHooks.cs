using System;
using System.Collections.Generic;
using UnityEngine;

// Callbacks that package editor code registers when it loads, for Editor features Unbound has no
// counterpart for (inspectors, package imports, player builds, the main toolbar). They are kept
// and never called, as in a Play mode session without those features (measured:
// tests/projects/editorload subscribe.*, register.*, later.events).
namespace UnityEditor
{
    public sealed partial class AssetDatabase
    {
        [Unbound.EditorFaithful("raised when the import window of AssetDatabase.ImportPackage is cancelled; Unbound shows no such window (measured: tests/projects/editorload later.events)")]
        public static event ImportPackageCallback importPackageCancelled;

        public unsafe delegate void ImportPackageCallback(string packageName);
        public unsafe delegate void ImportPackageFailedCallback(string packageName, string errorMessage);
    }

    public sealed partial class PrefabUtility
    {
        [Unbound.EditorFaithful("raised by PrefabUtility.RevertPrefabInstance, which Unbound does not implement and warns (measured: tests/projects/editorload later.events)")]
        public static event Action<GameObject> prefabInstanceReverted;
    }

    public sealed partial class PluginImporter
    {
        IncludeInBuildDelegate m_IncludeInBuildDelegate;

        /// <summary>Decides whether the plugin goes into a build instead of the importer's settings.</summary>
        public void SetIncludeInBuildDelegate(IncludeInBuildDelegate includeInBuildDelegate)
        {
            m_IncludeInBuildDelegate = includeInBuildDelegate;
            if (includeInBuildDelegate != null) PromoteCached();
        }

        internal bool HasIncludeInBuildDelegate => m_IncludeInBuildDelegate != null;

        internal bool EvaluateIncludeInBuildDelegate() =>
            m_IncludeInBuildDelegate == null || m_IncludeInBuildDelegate(assetPath);

        internal void ClearDomainIncludeInBuildDelegate(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null || m_IncludeInBuildDelegate == null) return;
            Delegate kept = null;
            bool changed = false;
            foreach (var item in m_IncludeInBuildDelegate.GetInvocationList())
            {
                if (Unbound.Runtime.GameDomain.BelongsTo(item, oldContext)) { changed = true; continue; }
                kept = Delegate.Combine(kept, item);
            }
            if (changed) m_IncludeInBuildDelegate = (IncludeInBuildDelegate)kept;
        }

        public unsafe delegate bool IncludeInBuildDelegate(string path);
    }

    /// <summary>A part of the main toolbar that a package adds; Unbound draws no toolbar.</summary>
    internal partial class SubToolbar
    {
        public SubToolbar() { }

        public float Width { get; set; }

        [Unbound.EditorFaithful("the main toolbar draws its parts; Unbound draws no toolbar")]
        public virtual void OnGUI(Rect rect) { }
    }

    internal partial class Toolbar
    {
        static readonly List<SubToolbar> s_SubToolbars = new List<SubToolbar>();

        internal static void AddSubToolbar(SubToolbar subToolbar) => s_SubToolbars.Add(subToolbar);

        internal static void RemoveDomainSubToolbars(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            s_SubToolbars.RemoveAll(t => t != null && Unbound.Runtime.GameDomain.BelongsTo(t.GetType(), oldContext));
            if (get != null)
            {
                var backend = get.ExistingWindowBackend;
                var protectedRootImgui = (backend as UnityEditor.UIElements.DefaultWindowBackend)?.RootImguiContainer;
                var visualTree = backend?.visualTree as UnityEngine.UIElements.VisualElement;
                if (visualTree != null)
                    StripDomainVisualTree(visualTree, oldContext, protectedRootImgui);
                if (get.m_Root != null && (visualTree == null || get.m_Root.hierarchy.parent == null))
                    StripDomainVisualTree(get.m_Root, oldContext, null);
            }
        }

        static T StripDomainDelegate<T>(T current, System.Runtime.Loader.AssemblyLoadContext oldContext, out bool removedAny) where T : Delegate
        {
            removedAny = false;
            if (current == null) return null;
            Delegate kept = null;
            foreach (var item in current.GetInvocationList())
            {
                if (Unbound.Runtime.GameDomain.BelongsTo(item, oldContext))
                {
                    removedAny = true;
                    continue;
                }
                kept = Delegate.Combine(kept, item);
            }
            return removedAny ? (T)kept : current;
        }

        static void StripDomainVisualTree(
            UnityEngine.UIElements.VisualElement root,
            System.Runtime.Loader.AssemblyLoadContext oldContext,
            UnityEngine.UIElements.IMGUIContainer protectedRootImgui)
        {
            if (root == null) return;
            StripElementDomainState(root, oldContext);
            for (int i = root.hierarchy.childCount - 1; i >= 0; i--)
            {
                var child = root.hierarchy[i];
                if (child == null) continue;
                bool removeChild = Unbound.Runtime.GameDomain.BelongsTo(child.GetType(), oldContext);
                if (!removeChild && child is UnityEngine.UIElements.IMGUIContainer ic)
                {
                    ic.m_OnGUIHandler = StripDomainDelegate(ic.m_OnGUIHandler, oldContext, out bool removedGui);
                    if (removedGui && ic.m_OnGUIHandler == null && !ReferenceEquals(ic, protectedRootImgui))
                        removeChild = true;
                }
                if (removeChild)
                {
                    child.RemoveFromHierarchy();
                    continue;
                }
                StripDomainVisualTree(child, oldContext, protectedRootImgui);
            }
        }

        static void StripElementDomainState(
            UnityEngine.UIElements.VisualElement element,
            System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (element is UnityEngine.UIElements.IMGUIContainer ic && ic.m_OnGUIHandler != null)
                ic.m_OnGUIHandler = StripDomainDelegate(ic.m_OnGUIHandler, oldContext, out _);
            if (element.userData != null && Unbound.Runtime.GameDomain.BelongsTo(element.userData.GetType(), oldContext))
                element.userData = null;
            if (element.generateVisualContent != null)
                element.generateVisualContent = StripDomainDelegate(element.generateVisualContent, oldContext, out _);
            element.m_UaCallbacks?.RemoveDomainCallbacks(oldContext);
        }

        [Unbound.EditorFaithful("repaints the main toolbar; Unbound draws no toolbar")]
        internal static void RepaintToolbar() { }
    }
}

namespace UnityEditor.Analytics
{
    public static partial class AnalyticsSettings
    {
        [Unbound.EditorFaithful("raised while a player is built; Unbound builds none (measured: tests/projects/editorload later.events)")]
        public static event RequireInBuildDelegate OnRequireInBuildHandler;

        public unsafe delegate bool RequireInBuildDelegate();
    }
}

namespace UnityEditor.Purchasing
{
    public static partial class PurchasingSettings
    {
        [Unbound.EditorFaithful("sets whether the in-app purchasing plugins go into player builds; Unbound builds none")]
        internal static void ApplyEnableSettings(BuildTarget target) { }
    }
}
