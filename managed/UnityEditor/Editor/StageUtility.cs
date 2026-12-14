using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityEditor.SceneManagement
{
    /// <summary>Stages: delegates to <see cref="StageNavigationManager"/> so main stage and opened
    /// <see cref="PrefabStage"/> stages stay consistent.</summary>
    public static partial class StageUtility
    {
        static readonly HashSet<GameObject> s_HiddenForInContextEditing = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);

        internal enum ContextRenderMode
        {
            Normal = 0,
            GreyedOut = 1,
            Hidden = 2,
        }

        internal static int HiddenForInContextEditingCount => s_HiddenForInContextEditing.Count;

        internal static void SetPrefabInstanceHiddenForInContextEditing(GameObject gameObject, bool hide)
        {
            if (hide)
            {
                if (gameObject != null) s_HiddenForInContextEditing.Add(gameObject);
            }
            else if (!ReferenceEquals(gameObject, null))
            {
                s_HiddenForInContextEditing.Remove(gameObject);
            }
            if (!ReferenceEquals(gameObject, null) && !gameObject.m_Destroyed)
                Unbound.Runtime.RenderWorldNative.RefreshSubtreeSceneCullingMask(gameObject);
        }

        internal static bool IsPrefabInstanceHiddenForInContextEditing(GameObject gameObject)
        {
            if (gameObject == null) throw new ArgumentNullException(nameof(gameObject));
            if (s_HiddenForInContextEditing.Count == 0) return false;
            for (var t = gameObject.transform; t != null; t = t.parent)
                if (s_HiddenForInContextEditing.Contains(t.gameObject)) return true;
            return false;
        }

        internal static void ClearDomainState() => s_HiddenForInContextEditing.Clear();

        public static bool IsGameObjectRenderedByCamera(GameObject gameObject, Camera camera)
        {
            if (gameObject == null || gameObject.m_Destroyed) return false;
            if (camera == null) return true;
            return (gameObject.EffectiveStageSceneCullingMask & camera.EffectiveSceneCullingMask) != 0UL;
        }

        public static bool IsGameObjectRenderedByCameraAndPartOfEditableScene(GameObject gameObject, Camera camera)
        {
            if (!IsGameObjectRenderedByCamera(gameObject, camera)) return false;
            var stage = GetCurrentStage();
            if (stage is PreviewSceneStage pss)
                return pss.scene.IsValid() && gameObject.scene == pss.scene;
            return !gameObject.scene.IsValid() || !Unbound.Runtime.SceneRegistry.Get(gameObject.m_Scene)?.IsPreview == true;
        }

        internal static bool IsGizmoCulledBySceneCullingMasksOrFocusedScene(GameObject gameObject, Camera camera) =>
            !IsGameObjectRenderedByCamera(gameObject, camera);

        public static Stage GetCurrentStage() => StageNavigationManager.instance.currentStage;

        public static MainStage GetMainStage() => StageNavigationManager.instance.mainStage;

        public static Stage GetStage(GameObject gameObject) => gameObject != null ? GetStage(gameObject.scene) : null;

        public static Stage GetStage(Scene scene) => StageNavigationManager.instance.GetStage(scene);

        public static void GoToMainStage() =>
            StageNavigationManager.instance.GoToMainStage(StageNavigationManager.Analytics.ChangeType.GoToMainViaUnknown);

        public static void GoBackToPreviousStage() =>
            StageNavigationManager.instance.NavigateBack(StageNavigationManager.Analytics.ChangeType.NavigateBackViaUnknown);

        public static void GoToStage(Stage stage, bool setAsFirstItemAfterMainStage) =>
            StageNavigationManager.instance.SwitchToStage(stage, setAsFirstItemAfterMainStage, StageNavigationManager.Analytics.ChangeType.Unknown);

        public static void PlaceGameObjectInCurrentStage(GameObject gameObject) =>
            StageNavigationManager.instance.PlaceGameObjectInCurrentStage(gameObject);
    }
}
