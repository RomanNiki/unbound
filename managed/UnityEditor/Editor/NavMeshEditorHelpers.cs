using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityEditor.AI
{
    /// <summary>The Editor's NavMesh helpers packages use to collect sources (NavMeshSurface does
    /// when it bakes in an Editor stage) and manage Navigation window/diagram UI helpers.</summary>
    public static partial class NavMeshEditorHelpers
    {
        const string k_OpenAgentSettings = "NavMeshAgentInspector-OpenAgentSettings";
        const int k_DiagramDivs = 20;

        static readonly Vector3[] s_CylinderOutline = new Vector3[k_DiagramDivs * 2];
        static readonly Vector3[] s_TopRim = new Vector3[k_DiagramDivs];
        static readonly Vector3[] s_ClimbRim = new Vector3[k_DiagramDivs];
        static readonly Vector3[] s_GroundReference = new Vector3[2];
        static readonly Vector3[] s_Ground = new Vector3[5];
        static readonly Vector3[] s_RadiusLine = new Vector3[2];

        internal static readonly bool isPackageInstalled;

        static NavMeshEditorHelpers()
        {
            if (!Compat.NavMeshEditorRestMeasured)
                return;

            isPackageInstalled = CheckPackageInstalled();

            EditorApplication.delayCall += () =>
            {
                if (Compat.NavMeshEditorRestMeasured && SessionState.GetBool(k_OpenAgentSettings, false))
                {
                    SessionState.SetBool(k_OpenAgentSettings, false);
                    OpenAgentSettings(-1);
                }
            };
        }

        internal static bool CheckPackageInstalled()
        {
            // Prefer ProjectPath (Unbound's ProjectView, where resolved registry, local, and
            // built-in packages live under Packages/<name>) over ProjectRootPath.
            var root = !string.IsNullOrEmpty(ProjectInfo.ProjectPath) ? ProjectInfo.ProjectPath : ProjectInfo.ProjectRootPath;
            var packagePath = !string.IsNullOrEmpty(root)
                ? Path.Combine(root, "Packages", "com.unity.ai.navigation", "package.json")
                : Path.GetFullPath("Packages/com.unity.ai.navigation/package.json");
            return File.Exists(packagePath);
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        public static void OpenAgentSettings(int agentTypeID)
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshEditorHelpers.OpenAgentSettings");
                return;
            }
            if (!isPackageInstalled)
            {
                if (EditorUtility.DisplayDialog(
                        L10n.Tr("AI Navigation Package Not Installed"),
                        L10n.Tr("Agent types cannot be configured, because the AI Navigation package is not installed. Would you like to install it?"),
                        L10n.Tr("Install"),
                        L10n.Tr("Cancel")))
                {
                    PackageManager.Client.Add("com.unity.ai.navigation");
                    SessionState.SetBool(k_OpenAgentSettings, true);
                }
                else
                {
                    Debug.LogWarning(L10n.Tr("Unable to open Agent settings because the Navigation window is not available. Please install the AI Navigation package to add that window."));
                }
            }

            agentTypeSettingsClicked?.Invoke(agentTypeID);
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        public static void OpenAreaSettings()
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshEditorHelpers.OpenAreaSettings");
                return;
            }
            if (!isPackageInstalled)
                Debug.LogWarning(L10n.Tr("Unable to open Area settings because the Navigation window is not available. Please install the AI Navigation package to add that window."));

            areaSettingsClicked?.Invoke();
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        internal static void DisplayInstallPackageButtonIfNeeded()
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshEditorHelpers.DisplayInstallPackageButtonIfNeeded");
                return;
            }
            if (isPackageInstalled)
                return;
            if (GUILayout.Button(Content.InstallPackage))
                PackageManager.Client.Add("com.unity.ai.navigation");
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        public static void DrawAgentDiagram(Rect rect, float agentRadius, float agentHeight, float agentClimb, float agentSlope)
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshEditorHelpers.DrawAgentDiagram");
                return;
            }
            if (Event.current.type != EventType.Repaint)
                return;

            float cylinderRadius = agentRadius;
            float cylinderHeight = agentHeight;
            float stepHeight = agentClimb;
            float squash = 0.35f;
            float paddingTop = 20.0f;
            float paddingBottom = 10.0f;

            float viewSize = rect.height - (paddingTop + paddingBottom);
            float scale = Mathf.Min(
                viewSize / (cylinderHeight + cylinderRadius * 2.0f * squash),
                viewSize / (cylinderRadius * 2.0f));

            cylinderHeight *= scale;
            cylinderRadius *= scale;
            stepHeight *= scale;
            stepHeight = Mathf.Min(stepHeight, viewSize - cylinderRadius * squash);

            float baseX = rect.xMin + rect.width * 0.5f;
            float baseY = rect.yMax - paddingBottom - cylinderRadius * squash;

            for (int i = 0; i < k_DiagramDivs; i++)
            {
                float angle = (float)i / (float)(k_DiagramDivs - 1) * Mathf.PI;
                float dx = Mathf.Cos(angle);
                float dy = Mathf.Sin(angle);
                s_CylinderOutline[i] = new Vector3(baseX + dx * cylinderRadius, baseY - cylinderHeight - dy * cylinderRadius * squash, 0f);
                s_CylinderOutline[i + k_DiagramDivs] = new Vector3(baseX - dx * cylinderRadius, baseY + dy * cylinderRadius * squash, 0f);
                s_TopRim[i] = new Vector3(baseX - dx * cylinderRadius, baseY - cylinderHeight + dy * cylinderRadius * squash, 0f);
                s_ClimbRim[i] = new Vector3(baseX - dx * cylinderRadius, baseY - stepHeight + dy * cylinderRadius * squash, 0f);
            }

            Color oldColor = Handles.color;

            float startX = rect.xMin;
            float startY = baseY - stepHeight;
            float stepX = baseX - viewSize * 0.75f;
            float stepY = baseY;
            float slopeStartX = baseX + viewSize * 0.75f;
            float slopeStartY = baseY;
            float length = Mathf.Min(rect.xMax - slopeStartX, viewSize);
            float slopeEndX = slopeStartX + Mathf.Cos(agentSlope * Mathf.Deg2Rad) * length;
            float slopeEndY = slopeStartY - Mathf.Sin(agentSlope * Mathf.Deg2Rad) * length;

            s_GroundReference[0] = new Vector3(startX, baseY, 0.0f);
            s_GroundReference[1] = new Vector3(slopeStartX + length, baseY, 0.0f);

            s_Ground[0] = new Vector3(startX, startY, 0.0f);
            s_Ground[1] = new Vector3(stepX, startY, 0.0f);
            s_Ground[2] = new Vector3(stepX, stepY, 0.0f);
            s_Ground[3] = new Vector3(slopeStartX, slopeStartY, 0.0f);
            s_Ground[4] = new Vector3(slopeEndX, slopeEndY, 0.0f);

            Handles.color = EditorGUIUtility.isProSkin ? new Color(0f, 0f, 0f, 0.5f) : new Color(1f, 1f, 1f, 0.5f);
            Handles.DrawAAPolyLine(2.0f, s_GroundReference);

            Handles.color = EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.5f) : new Color(0f, 0f, 0f, 0.5f);
            Handles.DrawAAPolyLine(3.0f, s_Ground);

            Handles.color = Color.Lerp(new Color(0.0f, 0.75f, 1.0f, 1.0f), new Color(0.5f, 0.5f, 0.5f, 0.5f), 0.2f);
            Handles.DrawAAConvexPolygon(s_CylinderOutline);

            if (agentClimb <= agentHeight)
            {
                Handles.color = new Color(0f, 0f, 0f, 0.5f);
                Handles.DrawAAPolyLine(2.0f, s_ClimbRim);
            }

            Handles.color = new Color(1f, 1f, 1f, 0.4f);
            Handles.DrawAAPolyLine(2.0f, s_TopRim);

            s_RadiusLine[0] = new Vector3(baseX, baseY - cylinderHeight, 0f);
            s_RadiusLine[1] = new Vector3(baseX + cylinderRadius, baseY - cylinderHeight, 0f);
            Handles.color = new Color(0f, 0f, 0f, 0.5f);
            Handles.DrawAAPolyLine(2.0f, s_RadiusLine);

            GUI.Label(new Rect(baseX + cylinderRadius + 5f, baseY - cylinderHeight * 0.5f - 10f, 150f, 20f), UnityString.Format("H = {0}", agentHeight));
            GUI.Label(new Rect(baseX, baseY - cylinderHeight - cylinderRadius * squash - 15f, 150f, 20f), UnityString.Format("R = {0}", agentRadius));
            GUI.Label(new Rect((startX + stepX) * 0.5f - 20f, startY - 15f, 150f, 20f), UnityString.Format("{0}", agentClimb));
            GUI.Label(new Rect(slopeStartX + 20f, slopeStartY - 15f, 150f, 20f), UnityString.Format("{0}\u00b0", agentSlope));

            Handles.color = oldColor;
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        public static void DrawBuildDebug(NavMeshData navMeshData)
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshEditorHelpers.DrawBuildDebug");
                return;
            }
            DrawBuildDebug(navMeshData, NavMeshBuildDebugFlags.All);
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        public static void DrawBuildDebug(NavMeshData navMeshData, NavMeshBuildDebugFlags flags)
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshEditorHelpers.DrawBuildDebug");
                return;
            }
            if (navMeshData == null || flags == NavMeshBuildDebugFlags.None || navMeshData.m_Tiles.Count == 0)
                return;
            Stubs.Ignored("UnityEditor.AI.NavMeshEditorHelpers.DrawBuildDebug",
                "scene-view NavMesh build debug gizmo rendering is not implemented");
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        [Unbound.EditorFaithful("Unbound has no legacy Navigation editor window UI to configure (tests/projects/navmesheditor navh.setupLegacy)")]
        internal static void SetupLegacyNavigationWindow()
        {
            if (!Compat.NavMeshEditorRestMeasured)
                Stubs.NotImplemented("UnityEditor.AI.NavMeshEditorHelpers.SetupLegacyNavigationWindow");
        }

        static class Content
        {
            public static readonly GUIContent InstallPackage = EditorGUIUtility.TrTextContent(
                "Install AI Navigation Package",
                "Install the AI Navigation package in order to access all navigation components and workflows.");
        }

        internal static bool HasPendingAgentDebugInfoRequests() => false;

        internal static void GetAgentsDebugInfoRejectedRequestsCount(out int rejected, out int allowed)
        {
            rejected = 0;
            allowed = 10;
        }

        public static void CollectSourcesInStage(Bounds includedWorldBounds, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            bool generateLinksByDefault, List<NavMeshBuildMarkup> markups, bool includeOnlyMarkedObjects, Scene stageProxy, List<NavMeshBuildSource> results) =>
            UnityEngine.AI.NavMeshBuilder.CollectSourcesInScene(includedWorldBounds, null, includedLayerMask, geometry, defaultArea, generateLinksByDefault,
                markups, includeOnlyMarkedObjects, stageProxy, results);

        public static void CollectSourcesInStage(Bounds includedWorldBounds, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            List<NavMeshBuildMarkup> markups, Scene stageProxy, List<NavMeshBuildSource> results) =>
            CollectSourcesInStage(includedWorldBounds, includedLayerMask, geometry, defaultArea, false, markups, false, stageProxy, results);

        public static void CollectSourcesInStage(Transform root, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            bool generateLinksByDefault, List<NavMeshBuildMarkup> markups, bool includeOnlyMarkedObjects, Scene stageProxy, List<NavMeshBuildSource> results) =>
            UnityEngine.AI.NavMeshBuilder.CollectSourcesInScene(null, root, includedLayerMask, geometry, defaultArea, generateLinksByDefault,
                markups, includeOnlyMarkedObjects, stageProxy, results);

        public static void CollectSourcesInStage(Transform root, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            List<NavMeshBuildMarkup> markups, Scene stageProxy, List<NavMeshBuildSource> results) =>
            CollectSourcesInStage(root, includedLayerMask, geometry, defaultArea, false, markups, false, stageProxy, results);
    }

    /// <summary>The Editor's former NavMesh builder: its stage collection is what
    /// NavMeshEditorHelpers collects (Unity 6000.0 marks these as upgradable to it).</summary>
    [System.Obsolete("UnityEditor NavMeshBuilder has been deprecated. Use UnityEngine.AI.NavMeshBuilder instead.")]
    public sealed partial class NavMeshBuilder
    {
        const string k_UseHelpers = "Use NavMeshEditorHelpers.CollectSourcesInStage() instead. (UnityUpgradable) -> NavMeshEditorHelpers.CollectSourcesInStage(*)";

        [System.Obsolete(k_UseHelpers)]
        public static void CollectSourcesInStage(Bounds includedWorldBounds, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            bool generateLinksByDefault, List<NavMeshBuildMarkup> markups, bool includeOnlyMarkedObjects, Scene stageProxy, List<NavMeshBuildSource> results) =>
            NavMeshEditorHelpers.CollectSourcesInStage(includedWorldBounds, includedLayerMask, geometry, defaultArea, generateLinksByDefault, markups,
                includeOnlyMarkedObjects, stageProxy, results);

        [System.Obsolete(k_UseHelpers)]
        public static void CollectSourcesInStage(Bounds includedWorldBounds, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            List<NavMeshBuildMarkup> markups, Scene stageProxy, List<NavMeshBuildSource> results) =>
            NavMeshEditorHelpers.CollectSourcesInStage(includedWorldBounds, includedLayerMask, geometry, defaultArea, markups, stageProxy, results);

        [System.Obsolete(k_UseHelpers)]
        public static void CollectSourcesInStage(Transform root, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            bool generateLinksByDefault, List<NavMeshBuildMarkup> markups, bool includeOnlyMarkedObjects, Scene stageProxy, List<NavMeshBuildSource> results) =>
            NavMeshEditorHelpers.CollectSourcesInStage(root, includedLayerMask, geometry, defaultArea, generateLinksByDefault, markups,
                includeOnlyMarkedObjects, stageProxy, results);

        [System.Obsolete(k_UseHelpers)]
        public static void CollectSourcesInStage(Transform root, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            List<NavMeshBuildMarkup> markups, Scene stageProxy, List<NavMeshBuildSource> results) =>
            NavMeshEditorHelpers.CollectSourcesInStage(root, includedLayerMask, geometry, defaultArea, markups, stageProxy, results);

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SceneData, Object> s_NavMeshSettings =
            new System.Runtime.CompilerServices.ConditionalWeakTable<SceneData, Object>();

        static bool s_AsyncRunning;
        static int s_AsyncGeneration;

        public static bool isRunning => s_AsyncRunning;

        /// <summary>The active scene's legacy NavMeshSettings object (matches the Unity 6000.0.71f1
        /// Editor type identity, tests/projects/uitknav navb.settingsObj; serialized properties are
        /// not yet exposed via SerializedObject).</summary>
        public static Object navMeshSettingsObject
        {
            get
            {
                var active = SceneRegistry.Active;
                if (active == null) return null;
                Stubs.Ignored("UnityEditor.AI.NavMeshBuilder.navMeshSettingsObject",
                    "NavMeshSettings serialized properties (m_BuildSettings, m_NavMeshData) are not yet exposed via SerializedObject");
                if (!s_NavMeshSettings.TryGetValue(active, out var obj) || obj == null)
                {
                    obj = ObjectConstruction.CreateWithBacking(typeof(Object));
                    s_NavMeshSettings.Remove(active);
                    s_NavMeshSettings.Add(active, obj);
                }
                return obj;
            }
        }

        internal static Object sceneNavMeshData
        {
            get => SceneNavMesh.GetSceneData(SceneRegistry.Active);
            set => SceneNavMesh.SetSceneData(SceneRegistry.Active, value);
        }

        static NavMeshData BuildLoadedScenesNavMesh()
        {
            var settings = NavMesh.GetSettingsByID(0);
            var sources = new List<NavMeshBuildSource>();
            var bounds = default(Bounds);
            bool hasBounds = false;

            const uint k_NavigationStatic = 8u;
            foreach (var go in Object.FindObjectsByType<GameObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.InstanceID))
            {
                if (!go.activeInHierarchy || (go.m_StaticEditorFlags & k_NavigationStatic) == 0) continue;
                #pragma warning disable 618
                int area = GameObjectUtility.GetNavMeshArea(go);
                #pragma warning restore 618
                var filter = go.GetComponent<MeshFilter>();
                var renderer = go.GetComponent<MeshRenderer>();
                if (filter != null && filter.sharedMesh != null && renderer != null && renderer.enabled)
                {
                    sources.Add(new NavMeshBuildSource
                    {
                        shape = NavMeshBuildSourceShape.Mesh,
                        sourceObject = filter.sharedMesh,
                        transform = go.transform.localToWorldMatrix,
                        component = filter,
                        area = area,
                    });
                    if (!hasBounds) { bounds = renderer.bounds; hasBounds = true; }
                    else bounds.Encapsulate(renderer.bounds);
                }
                var terrain = go.GetComponent<Terrain>();
                if (terrain != null && terrain.enabled && terrain.terrainData != null)
                {
                    var size = terrain.terrainData.size;
                    var pos = terrain.transform.position;
                    var tBounds = new Bounds(pos + size * 0.5f, size);
                    sources.Add(new NavMeshBuildSource
                    {
                        shape = NavMeshBuildSourceShape.Terrain,
                        sourceObject = terrain.terrainData,
                        transform = Matrix4x4.Translate(pos),
                        component = terrain,
                        area = area,
                    });
                    if (!hasBounds) { bounds = tBounds; hasBounds = true; }
                    else bounds.Encapsulate(tBounds);
                }
            }

            if (!hasBounds) return new NavMeshData(settings.agentTypeID);
            return UnityEngine.AI.NavMeshBuilder.BuildNavMeshData(settings, sources, bounds, Vector3.zero, Quaternion.identity)
                ?? new NavMeshData(settings.agentTypeID);
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        public static void BuildNavMesh()
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshBuilder.BuildNavMesh");
                return;
            }
            Cancel();
            var data = BuildLoadedScenesNavMesh();
            SceneNavMesh.SetBakedData(SceneRegistry.Active, data);
            Stubs.Ignored("UnityEditor.AI.NavMeshBuilder.BuildNavMesh",
                "writing baked <Scene>/NavMesh.asset and reading per-scene NavMeshSettings.m_BuildSettings are not implemented");
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        public static void BuildNavMeshAsync()
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshBuilder.BuildNavMeshAsync");
                return;
            }
            Stubs.Ignored("UnityEditor.AI.NavMeshBuilder.BuildNavMeshAsync",
                "writing baked <Scene>/NavMesh.asset and reading per-scene NavMeshSettings.m_BuildSettings are not implemented");
            int gen = ++s_AsyncGeneration;
            s_AsyncRunning = true;
            EditorApplication.delayCall += () =>
            {
                if (!s_AsyncRunning || s_AsyncGeneration != gen) return;
                s_AsyncRunning = false;
                var data = BuildLoadedScenesNavMesh();
                SceneNavMesh.SetBakedData(SceneRegistry.Active, data);
            };
        }

        [Unbound.ImplementedIn(Compat.NavMeshEditorRestFamily)]
        public static void BuildNavMeshForMultipleScenes(string[] paths)
        {
            if (!Compat.NavMeshEditorRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AI.NavMeshBuilder.BuildNavMeshForMultipleScenes");
                return;
            }
            if (paths == null) throw new NullReferenceException();
            if (paths.Length == 0) return;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool seenNull = false;
            for (int i = 0; i < paths.Length; i++)
            {
                if (paths[i] == null)
                {
                    if (seenNull)
                        throw new Exception("No duplicate scene names are allowed");
                    seenNull = true;
                }
                else if (!seen.Add(paths[i]))
                {
                    throw new Exception("No duplicate scene names are allowed");
                }
            }

            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            if (string.IsNullOrEmpty(paths[0]))
                throw new ArgumentException("Scene path cannot be null or empty.", nameof(paths));
            if (!SceneManagerInternal.SceneAssetExists(paths[0]))
                throw new ArgumentException($"Cannot open scene with path \"{paths[0]}\".");
            if (!EditorSceneManager.OpenScene(paths[0], OpenSceneMode.Single).IsValid())
                throw new Exception("Could not open scene: " + paths[0]);
            for (int i = 1; i < paths.Length; i++)
            {
                if (string.IsNullOrEmpty(paths[i]))
                    throw new ArgumentException("Scene path cannot be null or empty.", nameof(paths));
                if (!SceneManagerInternal.SceneAssetExists(paths[i]))
                    throw new ArgumentException($"Cannot open scene with path \"{paths[i]}\".");
                EditorSceneManager.OpenScene(paths[i], OpenSceneMode.Additive);
            }

            BuildNavMesh();
            Object asset = sceneNavMeshData;

            for (int i = 0; i < paths.Length; i++)
            {
                if (EditorSceneManager.OpenScene(paths[i], OpenSceneMode.Single).IsValid())
                {
                    // BuildNavMesh() replaces paths[0]'s on-disk <Scene>/NavMesh.asset before this
                    // reopen loop reloads the unsaved paths[0], leaving no stale pre-bake NavWorld
                    // entry on paths[0]; subsequent scenes (i > 0) keep their own loaded NavWorld
                    // data intact until saved and reloaded (measured: navb.multi.single, navb.multi.two).
                    if (i == 0)
                        SceneNavMesh.ClearLiveWorld(SceneRegistry.Active);
                    sceneNavMeshData = asset;
                }
            }

            Stubs.Ignored("UnityEditor.AI.NavMeshBuilder.BuildNavMeshForMultipleScenes",
                "writing baked NavMesh.asset files and saving scenes during multi-scene bake is not implemented");
        }

        public static void ClearAllNavMeshes() => SceneNavMesh.ClearAll();

        public static void Cancel()
        {
            s_AsyncRunning = false;
            s_AsyncGeneration++;
        }
    }

    /// <summary>Scene-view NavMesh visualization settings (matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/uitknav navvis.*).</summary>
    public sealed partial class NavMeshVisualizationSettings
    {
        static readonly Color32 k_DefaultHeightMeshColor = new Color32(255, 122, 202, 255);
        const float k_DefaultSelectedSurfacesOpacity = 0.5f;
        const float k_DefaultUnselectedSurfacesOpacity = 0.35f;

        public NavMeshVisualizationSettings() { }

        [System.Obsolete("showNavigation is no longer supported and will be removed.")]
        public static int showNavigation { get; set; }

        internal static bool showOnlySelectedSurfaces { get; set; }
        internal static Color32 heightMeshColor { get; set; } = k_DefaultHeightMeshColor;
        internal static float selectedSurfacesOpacity { get; set; } = k_DefaultSelectedSurfacesOpacity;
        internal static float unselectedSurfacesOpacity { get; set; } = k_DefaultUnselectedSurfacesOpacity;
        internal static bool showNavMesh { get; set; } = true;
        internal static bool showHeightMesh { get; set; }
        internal static bool showNavMeshPortals { get; set; }
        internal static bool showNavMeshLinks { get; set; }
        internal static bool showProximityGrid { get; set; }
        internal static bool showHeightMeshBVTree { get; set; }
        internal static bool showHeightMaps { get; set; }
        internal static bool showAgentPath { get; set; } = true;
        internal static bool showAgentPathInfo { get; set; }
        internal static bool showAgentNeighbours { get; set; }
        internal static bool showAgentWalls { get; set; }
        internal static bool showAgentAvoidance { get; set; }
        internal static bool showObstacleCarveHull { get; set; }

        internal static void ResetHeightMeshColor() => heightMeshColor = k_DefaultHeightMeshColor;
        internal static void ResetSelectedSurfacesOpacity() => selectedSurfacesOpacity = k_DefaultSelectedSurfacesOpacity;
        internal static void ResetUnselectedSurfacesOpacity() => unselectedSurfacesOpacity = k_DefaultUnselectedSurfacesOpacity;
    }
}
