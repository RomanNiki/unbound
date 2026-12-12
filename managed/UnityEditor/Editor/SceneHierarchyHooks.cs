using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityEditor.SceneManagement
{
    /// <summary>
    /// Hooks for customizing the Scene Hierarchy window and sub-scene hierarchy rules
    /// (Unity 6000.0 <c>SceneHierarchyHooks</c>, measured in tests/projects/sceneprefabrest).
    /// </summary>
    public static partial class SceneHierarchyHooks
    {
        [StructLayout(LayoutKind.Sequential)]
        public partial struct SubSceneInfo
        {
            public Transform transform;
            public Scene scene;
            public SceneAsset sceneAsset;
            public string sceneName;
            public Color32 color;

            public bool isValid => transform != null;
        }

        public static Func<SubSceneInfo[]> provideSubScenes;
        public static Func<SubSceneInfo, string> provideSubSceneName;
        public static event Action<GenericMenu, GameObject> addItemsToGameObjectContextMenu;
        public static event Action<GenericMenu, Scene> addItemsToSceneHeaderContextMenu;
        public static event Action<GenericMenu, SubSceneInfo> addItemsToSubSceneHeaderContextMenu;
        public static event Action<GenericMenu> addItemsToCreateMenu;

        [Unbound.EditorFaithful("Unbound has no open SceneHierarchyWindow instances to reload")]
        public static void ReloadAllSceneHierarchies() { }

        static Dictionary<Scene, SubSceneInfo> FetchSubSceneMap()
        {
            var provider = provideSubScenes;
            if (provider == null) return null;
            var infos = provider();
            if (infos == null || infos.Length == 0) return null;
            var map = new Dictionary<Scene, SubSceneInfo>(infos.Length);
            foreach (var info in infos)
            {
                if (info.isValid && info.scene.IsValid())
                    map[info.scene] = info;
            }
            return map;
        }

        static bool IsChildOrSameAsOtherTransform(Transform candidate, Transform target, Dictionary<Scene, SubSceneInfo> subScenes)
        {
            HashSet<Transform> visited = null;
            var cur = candidate;
            while (cur != null)
            {
                if (cur == target) return true;
                if (cur.parent != null)
                {
                    cur = cur.parent;
                }
                else if (subScenes != null && subScenes.TryGetValue(cur.gameObject.scene, out var info) && info.isValid)
                {
                    visited ??= new HashSet<Transform>();
                    if (!visited.Add(cur)) return false;
                    cur = info.transform;
                }
                else
                {
                    return false;
                }
            }
            return false;
        }

        public static bool CanSetNewParent(Transform transform, Transform newParent)
        {
            if (transform == null)
                throw new ArgumentNullException(nameof(transform));
            if (newParent == null)
                return true;
            var subScenes = FetchSubSceneMap();
            return !IsChildOrSameAsOtherTransform(newParent, transform, subScenes);
        }

        public static bool CanMoveTransformToScene(Transform transform, Scene scene)
        {
            if (transform == null)
                throw new ArgumentNullException(nameof(transform));
            if (!scene.IsValid())
                throw new ArgumentException("The scene is not valid", nameof(scene));

            var subScenes = FetchSubSceneMap();
            if (subScenes == null || !subScenes.TryGetValue(scene, out var subSceneInfo) || !subSceneInfo.isValid)
                return true;
            if (transform == subSceneInfo.transform)
                return false;
            return !IsChildOrSameAsOtherTransform(subSceneInfo.transform, transform, subScenes);
        }

        internal static void AddCustomGameObjectContextMenuItems(GenericMenu menu, GameObject gameObject) =>
            addItemsToGameObjectContextMenu?.Invoke(menu, gameObject);

        internal static void AddCustomSceneHeaderContextMenuItems(GenericMenu menu, Scene scene) =>
            addItemsToSceneHeaderContextMenu?.Invoke(menu, scene);

        internal static void AddCustomSubSceneHeaderContextMenuItems(GenericMenu menu, SubSceneInfo subSceneInfo) =>
            addItemsToSubSceneHeaderContextMenu?.Invoke(menu, subSceneInfo);

        internal static void AddCustomItemsToCreateMenu(GenericMenu menu) =>
            addItemsToCreateMenu?.Invoke(menu);
    }
}
