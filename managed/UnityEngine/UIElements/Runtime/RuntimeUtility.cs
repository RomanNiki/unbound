using System;
using System.Collections.Generic;
using Unbound.UIElements;

// The runtime side of UI Toolkit: the player panels, their per-frame update in the player loop
// (PreLateUpdate.UIElementsUpdatePanels), their rendering, and the default event system feeding
// them input.

namespace UnityEngine.UIElements
{
    internal static partial class UIElementsRuntimeUtility
    {
        public delegate BaseRuntimePanel CreateRuntimePanelDelegate(ScriptableObject ownerObject);

        static readonly Dictionary<int, Panel> s_Panels = new Dictionary<int, Panel>();
        static readonly List<Panel> s_SortedRuntimePanels = new List<Panel>();
        static bool s_PanelOrderingDirty = true;
        internal static int s_ResolvedSortingIndexMax;
        public static event Action<BaseRuntimePanel> onCreatePanel;

        static bool s_RegisteredPlayerloopCallback;
        static DefaultEventSystem s_DefaultEventSystem;
        static readonly List<PanelSettings> s_PotentiallyEmptyPanelSettings = new List<PanelSettings>();

        internal static DefaultEventSystem defaultEventSystem => s_DefaultEventSystem ??= new DefaultEventSystem();
        internal static Object activeEventSystem { get; private set; }
        internal static bool useDefaultEventSystem => activeEventSystem == null;

        public static BaseRuntimePanel FindOrCreateRuntimePanel(ScriptableObject ownerObject, CreateRuntimePanelDelegate createDelegate)
        {
            int id = ownerObject.GetInstanceID();
            if (s_Panels.TryGetValue(id, out var existing))
            {
                if (existing is BaseRuntimePanel runtime) return runtime;
                s_Panels.Remove(id);
            }
            var panel = createDelegate(ownerObject);
            s_Panels[id] = panel;
            s_PanelOrderingDirty = true;
            if (!s_RegisteredPlayerloopCallback)
            {
                s_RegisteredPlayerloopCallback = true;
                RegisterPlayerloopCallback();
            }
            onCreatePanel?.Invoke(panel);
            return panel;
        }

        public static void DisposeRuntimePanel(ScriptableObject ownerObject)
        {
            int id = ownerObject.GetInstanceID();
            if (s_Panels.TryGetValue(id, out var panel))
            {
                panel.Dispose();
                s_Panels.Remove(id);
                s_PanelOrderingDirty = true;
            }
        }

        internal static bool s_RuntimeDispatcherInitialized;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void ResetRuntimeEventDispatcher() =>
            RuntimePanel.s_EventDispatcher?.m_UaPointerState?.Reset();

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (s_Panels.Count > 0)
            {
                var snapshot = new List<Panel>(s_Panels.Values);
                s_Panels.Clear();
                for (int i = 0; i < snapshot.Count; i++)
                {
                    var panel = snapshot[i];
                    if (panel == null) continue;
                    if (panel.ownerObject is PanelSettings settings)
                    {
                        settings.ResetForDomainReload(oldContext);
                    }
                    if (!panel.disposed)
                    {
                        try { panel.Dispose(); }
                        catch (Exception) { }
                    }
                }
            }
            s_SortedRuntimePanels.Clear();
            s_UpdateScratch.Clear();
            s_PotentiallyEmptyPanelSettings.Clear();
            s_PanelOrderingDirty = true;
            s_ResolvedSortingIndexMax = 0;
            if (activeEventSystem is not null
                && (oldContext == null || Unbound.Runtime.GameDomain.BelongsTo(activeEventSystem.GetType(), oldContext)))
                activeEventSystem = null;
            s_DefaultEventSystem?.Reset();
            if (s_RuntimeDispatcherInitialized)
                ResetRuntimeEventDispatcher();
        }

        public static void RegisterPlayerloopCallback() => UaRuntimeHooks.Install();

        // The update hooks stay installed and update only the registered panels.
        public static void UnregisterPlayerloopCallback() =>
            Unbound.Runtime.Stubs.Ignored("UIElementsRuntimeUtility.UnregisterPlayerloopCallback", "does not stop the panels' updates");

        public static void RegisterEventSystem(Object eventSystem)
        {
            if (activeEventSystem != null && activeEventSystem != eventSystem && eventSystem.GetType().Name == "EventSystem")
                Debug.LogWarning("There can be only one active Event System.");
            activeEventSystem = eventSystem;
        }

        public static void UnregisterEventSystem(Object eventSystem)
        {
            if (activeEventSystem == eventSystem) activeEventSystem = null;
        }

        internal static void SetPanelOrderingDirty() => s_PanelOrderingDirty = true;

        internal static List<Panel> GetSortedPlayerPanels()
        {
            if (s_PanelOrderingDirty) SortPanels();
            return s_SortedRuntimePanels;
        }

        static void SortPanels()
        {
            s_SortedRuntimePanels.Clear();
            foreach (var panel in s_Panels.Values)
                if (panel.contextType == ContextType.Player && !panel.disposed) s_SortedRuntimePanels.Add(panel);
            s_SortedRuntimePanels.Sort((a, b) =>
            {
                var ra = a as BaseRuntimePanel;
                var rb = b as BaseRuntimePanel;
                if (ra == null || rb == null) return 0;
                float d = ra.sortingPriority - rb.sortingPriority;
                if (Mathf.Approximately(d, 0f)) return ra.m_RuntimePanelCreationIndex.CompareTo(rb.m_RuntimePanelCreationIndex);
                return d < 0 ? -1 : 1;
            });
            for (int i = 0; i < s_SortedRuntimePanels.Count; i++)
                if (s_SortedRuntimePanels[i] is BaseRuntimePanel r) r.resolvedSortingIndex = i;
            s_ResolvedSortingIndexMax = s_SortedRuntimePanels.Count - 1;
            s_PanelOrderingDirty = false;
        }

        internal static void MarkPotentiallyEmpty(PanelSettings settings)
        {
            if (!s_PotentiallyEmptyPanelSettings.Contains(settings)) s_PotentiallyEmptyPanelSettings.Add(settings);
        }

        internal static void RemoveUnusedPanels()
        {
            foreach (var settings in s_PotentiallyEmptyPanelSettings)
                if (settings != null && settings.m_AttachedUIDocuments.Count == 0) settings.DisposePanel();
            s_PotentiallyEmptyPanelSettings.Clear();
        }

        static readonly List<Panel> s_UpdateScratch = new List<Panel>();
        static bool s_UpdatingPanels;

        public static void UpdatePanels()
        {
            RemoveUnusedPanels();
            var sorted = GetSortedPlayerPanels();
            if (s_UpdatingPanels)
            {
                // Re-entrant call from inside a panel's Update(): take an isolated snapshot.
                var snapshot = new List<Panel>(sorted);
                for (int i = 0; i < snapshot.Count; i++)
                    if (snapshot[i] is BaseRuntimePanel runtime && !runtime.disposed) runtime.Update();
            }
            else
            {
                s_UpdatingPanels = true;
                s_UpdateScratch.Clear();
                s_UpdateScratch.AddRange(sorted);
                try
                {
                    for (int i = 0; i < s_UpdateScratch.Count; i++)
                        if (s_UpdateScratch[i] is BaseRuntimePanel runtime && !runtime.disposed) runtime.Update();
                }
                finally
                {
                    s_UpdateScratch.Clear();
                    s_UpdatingPanels = false;
                }
            }
            if (useDefaultEventSystem)
            {
                defaultEventSystem.isInputReady = true;
                defaultEventSystem.Update(DefaultEventSystem.UpdateMode.IgnoreIfAppNotFocused);
            }
            else if (s_DefaultEventSystem != null)
            {
                s_DefaultEventSystem.isInputReady = false;
            }
        }

        // Repainting runs game code (data bindings): the panels are iterated over a copy, in case a
        // callback creates or disposes panels.
        static readonly List<Panel> s_RepaintScratch = new List<Panel>();

        public static void RepaintPanels(bool onlyOffscreen)
        {
            s_RepaintScratch.Clear();
            s_RepaintScratch.AddRange(GetSortedPlayerPanels());
            foreach (var p in s_RepaintScratch)
            {
                if (!(p is BaseRuntimePanel runtime) || runtime.disposed || (onlyOffscreen && runtime.targetTexture == null)) continue;
                try
                {
                    runtime.Repaint(Event.current);
                }
                catch (Exception e)
                {
                    // One panel's failure does not keep the others from repainting.
                    Debug.LogException(e);
                }
            }
            s_RepaintScratch.Clear();
        }

        public static void RenderOffscreenPanels()
        {
            foreach (var p in GetSortedPlayerPanels())
                if (p is BaseRuntimePanel runtime && !runtime.drawsInCameras && runtime.targetTexture != null) runtime.Render();
        }

        public static void RepaintPanel(BaseRuntimePanel panel) => panel.Repaint(Event.current);

        public static void RenderPanel(BaseRuntimePanel panel, bool restoreState = true) => panel.Render();

        internal static Vector2 ScreenBottomLeftToPanelPosition(Vector2 position, int targetDisplay) =>
            FlipY(position, GetRuntimeDisplayHeight(targetDisplay));

        /// <summary>A display's height: a further display's own, else the screen's.</summary>
        internal static float GetRuntimeDisplayHeight(int targetDisplay) =>
            targetDisplay > 0 && targetDisplay < Display.displays.Length ? Display.displays[targetDisplay].systemHeight : Screen.height;

        /// <summary>A display's height as the Editor sees it: the Game view's for the display it shows
        /// (the screen, display 0, here), else as at runtime.</summary>
        internal static float GetEditorDisplayHeight(int targetDisplay) =>
            targetDisplay == 0 ? Screen.height : GetRuntimeDisplayHeight(targetDisplay);

        internal static Vector2 FlipY(Vector2 p, float displayHeight)
        {
            p.y = displayHeight - p.y;
            return p;
        }

        internal static Vector2 ScreenBottomLeftToPanelDelta(Vector2 delta) => new Vector2(delta.x, -delta.y);
    }
}

namespace Unbound.UIElements
{
    using UnityEngine;
    using UnityEngine.UIElements;

    /// <summary>Hooks UI Toolkit into the frame: panels update in PreLateUpdate.UIElementsUpdatePanels
    /// (as in Unity) and the screen panels draw over the scene each frame.</summary>
    internal static class UaRuntimeHooks
    {
        static bool s_Installed;

        internal static void Install()
        {
            if (s_Installed) return;
            s_Installed = true;
            Runtime.PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.PreLateUpdate.UIElementsUpdatePanels), UIElementsRuntimeUtility.UpdatePanels);
            PanelRendering.InstallFrameHook();
        }
    }
}
