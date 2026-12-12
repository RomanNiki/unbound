using System;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityEditor.SceneManagement
{
    /// <summary>A stage handle identifying either the main stage or a custom preview-scene stage.</summary>
    public partial struct StageHandle : IEquatable<StageHandle>
    {
        bool m_IsMainStage;
        Scene m_CustomScene;

        internal bool isMainStage => m_IsMainStage;

        internal Scene customScene => m_CustomScene;

        internal static StageHandle Main => new StageHandle { m_IsMainStage = true };

        internal static StageHandle Custom(Scene scene) => new StageHandle { m_CustomScene = scene };

        internal static StageHandle GetMainStageHandle() => Main;

        internal static StageHandle GetCurrentStageHandle() => StageNavigationManager.instance.currentStage.stageHandle;

        internal static StageHandle GetStageHandle(Scene scene)
        {
            if (scene.IsValid() && EditorSceneManager.IsPreviewScene(scene)) return Custom(scene);
            return Main;
        }

        public bool IsValid() => m_IsMainStage || m_CustomScene.IsValid();

        public bool Contains(GameObject gameObject)
        {
            if (!IsValid())
                throw new Exception("Stage is not valid.");
            if (gameObject == null) throw new ArgumentNullException(nameof(gameObject));
            var goScene = gameObject.scene;
            if (goScene.IsValid() && EditorSceneManager.IsPreviewScene(goScene))
                return goScene == m_CustomScene;
            return m_IsMainStage;
        }

        public T FindComponentOfType<T>() where T : Component
        {
            if (!IsValid())
                throw new Exception("Stage is not valid.");
            var all = Resources.FindObjectsOfTypeAll<T>();
            for (int i = 0; i < all.Length; i++)
            {
                var obj = all[i];
                if (obj == null) continue;
                var go = obj.gameObject;
                if (m_IsMainStage)
                {
                    if (!EditorUtility.IsPersistent(obj) && !EditorSceneManager.IsPreviewScene(go.scene))
                        return obj;
                }
                else if (go.scene == m_CustomScene)
                {
                    return obj;
                }
            }
            return null;
        }

        public T[] FindComponentsOfType<T>() where T : Component
        {
            if (!IsValid())
                throw new Exception("Stage is not valid.");
            var found = new System.Collections.Generic.List<T>();
            var all = Resources.FindObjectsOfTypeAll<T>();
            for (int i = 0; i < all.Length; i++)
            {
                var obj = all[i];
                if (obj == null) continue;
                var go = obj.gameObject;
                if (m_IsMainStage)
                {
                    if (!EditorUtility.IsPersistent(obj) && !EditorSceneManager.IsPreviewScene(go.scene))
                        found.Add(obj);
                }
                else if (go.scene == m_CustomScene)
                {
                    found.Add(obj);
                }
            }
            return found.ToArray();
        }

        public static bool operator ==(StageHandle s1, StageHandle s2) => s1.Equals(s2);

        public static bool operator !=(StageHandle s1, StageHandle s2) => !s1.Equals(s2);

        public override bool Equals(object other) => other is StageHandle h && Equals(h);

        public bool Equals(StageHandle other) => m_IsMainStage == other.m_IsMainStage && m_CustomScene == other.m_CustomScene;

        public override int GetHashCode() => m_IsMainStage ? 1 : m_CustomScene.GetHashCode();
    }

    public static partial class StageUtility
    {
        public static StageHandle GetMainStageHandle() => StageHandle.GetMainStageHandle();

        public static StageHandle GetCurrentStageHandle() => StageHandle.GetCurrentStageHandle();

        public static StageHandle GetStageHandle(GameObject gameObject) =>
            gameObject != null ? StageHandle.GetStageHandle(gameObject.scene) : default;

        public static StageHandle GetStageHandle(Scene scene) => StageHandle.GetStageHandle(scene);
    }
}
