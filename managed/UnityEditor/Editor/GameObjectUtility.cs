using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Unbound.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;

namespace UnityEditor
{
    public sealed partial class GameObjectUtility
    {
        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static string GetFirstItemPathAfterGameObjectCreationMenuItems()
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GameObjectUtility.GetFirstItemPathAfterGameObjectCreationMenuItems");
                return default;
            }
            return "GameObject/Center On Children";
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static int GetMonoBehavioursWithMissingScriptCount(GameObject go)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GameObjectUtility.GetMonoBehavioursWithMissingScriptCount");
                return default;
            }
            if (go == null) throw new ArgumentNullException(nameof(go));
            return go.m_MissingScriptCount;
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static int RemoveMonoBehavioursWithMissingScript(GameObject go)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GameObjectUtility.RemoveMonoBehavioursWithMissingScript");
                return default;
            }
            if (go == null) throw new ArgumentNullException(nameof(go));
            int removed = go.m_MissingScriptCount;
            if (removed > 0)
            {
                go.m_MissingScriptCount = 0;
                EditorUtility.SetDirty(go);
            }
            return removed;
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static GameObject[] DuplicateGameObjects(GameObject[] gameObjects)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GameObjectUtility.DuplicateGameObjects");
                return Array.Empty<GameObject>();
            }
            if (gameObjects == null)
                throw new ArgumentNullException("gameObjects array is null");
            if (gameObjects.Length == 0)
                return Array.Empty<GameObject>();

            for (int i = 0; i < gameObjects.Length; i++)
            {
                var go = gameObjects[i];
                if (go == null)
                    throw new ArgumentNullException("GameObject in gameObjects array is null");
                if (EditorUtility.IsPersistent(go) || go.m_IsPrefabAsset)
                    throw new ArgumentException("Duplicating Assets is unsupported by this function. Use AssetDatabase.CopyAsset to duplicate Assets.");
            }

            return Instantiation.CloneMultipleForDuplicate(gameObjects);
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static GameObject DuplicateGameObject(GameObject gameObject)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GameObjectUtility.DuplicateGameObject");
                return default;
            }
            if (gameObject == null)
                throw new ArgumentNullException("gameObject is null");
            if (EditorUtility.IsPersistent(gameObject) || gameObject.m_IsPrefabAsset)
                throw new ArgumentException("Duplicating Assets is unsupported by this function. Use AssetDatabase.CopyAsset to duplicate Assets.");

            var clones = Instantiation.CloneMultipleForDuplicate(new[] { gameObject });
            return clones.Length != 0 ? clones[0] : null;
        }

        /// <summary>"Gets the StaticEditorFlags of the GameObject specified" (Scripting API 6000.0):
        /// the flags its scene or prefab file gives it (m_StaticEditorFlags).</summary>
        public static StaticEditorFlags GetStaticEditorFlags(GameObject go)
        {
            if (go == null) throw new ArgumentNullException(nameof(go));
            return (StaticEditorFlags)go.m_StaticEditorFlags;
        }

        /// <summary>Sets the GameObject's StaticEditorFlags bitfield and marks it dirty (matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/editorutils go.flags.*: stores the full
        /// 32-bit value without masking or affecting children, and dirties even on a same-value
        /// write).</summary>
        public static void SetStaticEditorFlags(GameObject go, StaticEditorFlags flags)
        {
            if (go == null) throw new ArgumentNullException(nameof(go));
            go.m_StaticEditorFlags = unchecked((uint)flags);
            EditorUtility.SetDirty(go);
        }

        /// <summary>Whether any bit of <paramref name="flags"/> is set on <paramref name="go"/>
        /// (false for 0; matches the Unity 6000.0.71f1 Editor, tests/projects/editorutils
        /// go.flags.areSet.*).</summary>
        public static bool AreStaticEditorFlagsSet(GameObject go, StaticEditorFlags flags)
        {
            if (go == null) throw new ArgumentNullException(nameof(go));
            return (go.m_StaticEditorFlags & unchecked((uint)flags)) != 0;
        }

        internal static bool ContainsStatic(GameObject[] objects)
        {
            if (objects == null || objects.Length == 0) return false;
            for (int i = 0; i < objects.Length; i++)
                if (objects[i] != null && objects[i].isStatic) return true;
            return false;
        }

        internal static bool ContainsMainStageGameObjects(GameObject[] objects)
        {
            if (objects == null || objects.Length == 0) return false;
            for (int i = 0; i < objects.Length; i++)
                if (objects[i] != null && StageUtility.GetStageHandle(objects[i]).isMainStage) return true;
            return false;
        }

        internal static bool HasChildren(IEnumerable<GameObject> gameObjects) =>
            gameObjects.Any(go => go.transform.childCount > 0);

        internal enum ShouldIncludeChildren
        {
            HasNoChildren = -1,
            IncludeChildren = 0,
            DontIncludeChildren = 1,
            Cancel = 2,
        }

        internal static ShouldIncludeChildren DisplayUpdateChildrenDialogIfNeeded(IEnumerable<GameObject> gameObjects,
            string title, string message)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GameObjectUtility.DisplayUpdateChildrenDialogIfNeeded");
                return default;
            }
            if (!HasChildren(gameObjects))
                return ShouldIncludeChildren.HasNoChildren;

            return (ShouldIncludeChildren)EditorUtility.DisplayDialogComplex(
                title, message, L10n.Tr("Yes, change children"), L10n.Tr("No, this object only"), L10n.Tr("Cancel"));
        }

        internal static void SetDefaultParentForNewObject(GameObject gameObject, Transform parent = null, bool align = false)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GameObjectUtility.SetDefaultParentForNewObject");
                return;
            }
            if (parent == null && (parent = SceneView.GetDefaultParentObjectIfSet()) == null)
                return;

            if (align)
                SetParentAndAlign(gameObject, parent?.gameObject);
            else
                gameObject.transform.SetParent(parent);
        }

        /// <summary>Sets <paramref name="parent"/> as the parent of <paramref name="child"/>, resets
        /// local transform (or RectTransform anchoredPosition/z) and copies the parent's layer
        /// recursively (matches the Unity 6000.0.71f1 Editor,
        /// <c>tests/projects/editorutils</c> <c>go.align.*</c>).</summary>
        public static void SetParentAndAlign(GameObject child, GameObject parent)
        {
            if (parent == null) return;
            child.transform.SetParent(parent.transform, false);
            if (child.transform is RectTransform rectTransform)
            {
                rectTransform.anchoredPosition = Vector2.zero;
                Vector3 localPosition = rectTransform.localPosition;
                localPosition.z = 0f;
                rectTransform.localPosition = localPosition;
            }
            else
            {
                child.transform.localPosition = Vector3.zero;
            }
            child.transform.localRotation = Quaternion.identity;
            child.transform.localScale = Vector3.one;
            SetLayerRecursively(child, parent.layer);
        }

        static void SetLayerRecursively(GameObject go, int layer)
        {
            go.layer = layer;
            Transform t = go.transform;
            for (int i = 0; i < t.childCount; i++)
                SetLayerRecursively(t.GetChild(i).gameObject, layer);
        }

        public static ulong ModifyMaskIfGameObjectIsHiddenForPrefabModeInContext(ulong sceneCullingMask, GameObject gameObject)
        {
            if (!IsPrefabInstanceHiddenForInContextEditing(gameObject))
                return sceneCullingMask;
            if ((sceneCullingMask & SceneCullingMasks.MainStageExcludingPrefabInstanceObjectsOpenInPrefabMode) != 0UL)
                return sceneCullingMask & ~SceneCullingMasks.MainStageExcludingPrefabInstanceObjectsOpenInPrefabMode;
            return SceneCullingMasks.PrefabStagePrefabInstanceObjectsOpenInPrefabMode;
        }

        internal static bool IsPrefabInstanceHiddenForInContextEditing(GameObject go) =>
            StageUtility.IsPrefabInstanceHiddenForInContextEditing(go);

        [Obsolete("GetNavMeshArea has been deprecated. To relate a GameObject to an area type and retrieve their relation later, create a NavMeshBuildMarkup and pass it into UnityEngine.AI.NavMeshBuilder.CollectSources().")]
        public static int GetNavMeshArea(GameObject go)
        {
            if (go == null) throw new ArgumentNullException(nameof(go));
            return unchecked((int)go.m_NavMeshLayer);
        }

        [Obsolete("SetNavMeshArea has been deprecated. To relate a GameObject to an area type, create a NavMeshBuildMarkup and pass it into UnityEngine.AI.NavMeshBuilder.CollectSources().")]
        public static void SetNavMeshArea(GameObject go, int areaIndex)
        {
            if (go == null) throw new ArgumentNullException(nameof(go));
            go.m_NavMeshLayer = unchecked((uint)areaIndex);
            EditorUtility.SetDirty(go);
        }

        [Obsolete("GetNavMeshAreaFromName has been deprecated. Use NavMesh.GetAreaFromName instead. (UnityUpgradable) -> [UnityEngine] UnityEngine.AI.NavMesh.GetAreaFromName(*)")]
        public static int GetNavMeshAreaFromName(string name) => NavMesh.GetAreaFromName(name);

        [Obsolete("GetNavMeshAreaNames has been deprecated. Use NavMesh.GetAreaNames instead. (UnityUpgradable) -> [UnityEngine] UnityEngine.AI.NavMesh.GetAreaNames()")]
        public static string[] GetNavMeshAreaNames() => NavMesh.GetAreaNames();

        [Obsolete("GetNavMeshLayer has been deprecated. To relate a GameObject to an area type and retrieve their relation later, create a NavMeshBuildMarkup and pass it into UnityEngine.AI.NavMeshBuilder.CollectSources(). (UnityUpgradable) -> GetNavMeshArea(*)")]
        public static int GetNavMeshLayer(GameObject go) => GetNavMeshArea(go);

        [Obsolete("SetNavMeshLayer has been deprecated. To relate a GameObject to an area type, create a NavMeshBuildMarkup and pass it into UnityEngine.AI.NavMeshBuilder.CollectSources(). (UnityUpgradable) -> SetNavMeshArea(*)")]
        public static void SetNavMeshLayer(GameObject go, int areaIndex) => SetNavMeshArea(go, areaIndex);

        [Obsolete("GetNavMeshLayerFromName has been deprecated. Use NavMesh.GetAreaFromName instead. (UnityUpgradable) -> [UnityEngine] UnityEngine.AI.NavMesh.GetAreaFromName(*)")]
        public static int GetNavMeshLayerFromName(string name) => NavMesh.GetAreaFromName(name);

        [Obsolete("GetNavMeshLayerNames has been deprecated. Use NavMesh.GetAreaNames instead. (UnityUpgradable) -> [UnityEngine] UnityEngine.AI.NavMesh.GetAreaNames()")]
        public static string[] GetNavMeshLayerNames() => NavMesh.GetAreaNames();

        /// <summary>"Unique name for a new GameObject" among the children of
        /// <paramref name="parent"/> (null: the active scene's roots), Scripting API 6000.0: the
        /// name itself when no sibling has it, else the name with the lowest free incremental suffix
        /// of the project's naming scheme ("Prefab (1)", "Prefab (2)"; EditorSettings); a name that
        /// already ends in such a number counts on from it (tests/projects/objectfactory unique.*;
        /// other schemes and case differences unmeasured: names compare ordinally).</summary>
        public static string GetUniqueNameForSibling(Transform parent, string name) =>
            UniqueName(SiblingNames(parent, parent == null ? UnityEngine.SceneManagement.SceneManager.GetActiveScene() : default, null), name ?? "");

        /// <summary>Renames the GameObject, when a sibling has its name, as
        /// <see cref="GetUniqueNameForSibling"/> names a new one.</summary>
        public static void EnsureUniqueNameForSibling(GameObject self)
        {
            if (self == null) throw new ArgumentNullException(nameof(self));
            var unique = UniqueName(SiblingNames(self.transform.parent, self.scene, self), self.name);
            if (unique != self.name) self.name = unique;
        }

        static HashSet<string> SiblingNames(Transform parent, UnityEngine.SceneManagement.Scene scene, GameObject except)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (parent != null)
            {
                for (int i = 0; i < parent.childCount; i++)
                {
                    var child = parent.GetChild(i).gameObject;
                    if (child != except) names.Add(child.name);
                }
            }
            else if (scene.IsValid())
            {
                foreach (var root in scene.GetRootGameObjects())
                    if (root != except) names.Add(root.name);
            }
            return names;
        }

        internal static string UniqueName(HashSet<string> taken, string name)
        {
            if (!taken.Contains(name)) return name;
            var scheme = EditorSettings.gameObjectNamingScheme;
            int digits = Math.Max(1, EditorSettings.gameObjectNamingDigits);
            var stem = StemOf(name, scheme, out int numbered, out int existingWidth, out bool hadSuffix);
            // A name ending in a scheme suffix keeps at least its own digit width and searches from
            // max(1, numbered) (so widening gameObjectNamingDigits can keep the number padded, while
            // 0 advances to 1); exhausting int.MaxValue falls back to appending a fresh suffix to the
            // original name (matches Unity 6000.0.71f1, tests/projects/editorutils names.unique.*).
            if (hadSuffix)
            {
                int width = Math.Max(digits, existingWidth);
                for (long n = Math.Max(1, numbered); n <= int.MaxValue; n++)
                {
                    var candidate = Numbered(stem, (int)n, scheme, width);
                    if (!taken.Contains(candidate)) return candidate;
                }
            }
            for (long n = 1; n <= int.MaxValue; n++)
            {
                var candidate = Numbered(name, (int)n, scheme, digits);
                if (!taken.Contains(candidate)) return candidate;
            }
            return name;
        }

        static string Numbered(string stem, int n, EditorSettings.NamingScheme scheme, int digits)
        {
            var number = n.ToString("D" + digits, CultureInfo.InvariantCulture);
            return scheme switch
            {
                EditorSettings.NamingScheme.Dot => stem + "." + number,
                EditorSettings.NamingScheme.Underscore => stem + "_" + number,
                _ => stem + " (" + number + ")",
            };
        }

        /// <summary>The name without a trailing number of the scheme, that number, and its digit
        /// width (hadSuffix=false without one).</summary>
        static string StemOf(string name, EditorSettings.NamingScheme scheme, out int number, out int existingWidth, out bool hadSuffix)
        {
            number = 0;
            existingWidth = 0;
            hadSuffix = false;
            int end = name.Length;
            if (scheme == EditorSettings.NamingScheme.SpaceParenthesis)
            {
                if (end < 4 || name[end - 1] != ')') return name;
                end--;
            }
            int digitsStart = end;
            while (digitsStart > 0 && char.IsAsciiDigit(name[digitsStart - 1])) digitsStart--;
            if (digitsStart == end) return name;
            string separator = scheme switch
            {
                EditorSettings.NamingScheme.Dot => ".",
                EditorSettings.NamingScheme.Underscore => "_",
                _ => " (",
            };
            if (digitsStart < separator.Length || string.CompareOrdinal(name, digitsStart - separator.Length, separator, 0, separator.Length) != 0
                || !int.TryParse(name.AsSpan(digitsStart, end - digitsStart), NumberStyles.None, CultureInfo.InvariantCulture, out number))
            {
                number = 0;
                return name;
            }
            existingWidth = end - digitsStart;
            hadSuffix = true;
            return name.Substring(0, digitsStart - separator.Length);
        }
    }
}
