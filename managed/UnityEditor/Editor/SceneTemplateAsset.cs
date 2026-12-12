using System;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityEditor.SceneTemplate
{
    public enum TemplateInstantiationMode
    {
        Clone = 0,
        Reference = 1,
    }

    public partial interface ISceneTemplatePipeline
    {
        bool IsValidTemplateForInstantiation(SceneTemplateAsset sceneTemplateAsset);
        void BeforeTemplateInstantiation(SceneTemplateAsset sceneTemplateAsset, bool isAdditive, string sceneName);
        void AfterTemplateInstantiation(SceneTemplateAsset sceneTemplateAsset, Scene scene, bool isAdditive, string sceneName);
    }

    [Serializable]
    public sealed partial class DependencyInfo
    {
        public Object dependency;
        public TemplateInstantiationMode instantiationMode;

        public DependencyInfo() { }
    }

    /// <summary>
    /// A Scene Template asset (<c>.scenetemplate</c>): holds the template scene, display metadata,
    /// dependency list and optional <see cref="ISceneTemplatePipeline"/> script (Unity 6000.0
    /// <c>SceneTemplateAsset</c>, measured in tests/projects/sceneprefabrest).
    /// </summary>
    [Serializable]
    [ExcludeFromPreset]
    [AssetFileNameExtension("scenetemplate")]
    [HelpURL("scene-templates")]
    public partial class SceneTemplateAsset : ScriptableObject
    {
        public SceneAsset templateScene;
        public string templateName;
        public string description;
        public Texture2D preview;
        public DependencyInfo[] dependencies;
        public MonoScript templatePipeline;
        public Texture2D badge;
        public bool addToDefaults;

        public SceneTemplateAsset() { }

        void OnEnable()
        {
            if (dependencies == null)
                dependencies = Array.Empty<DependencyInfo>();
        }

        public bool isValid => templateScene;

        internal bool hasCloneableDependencies =>
            dependencies != null && dependencies.Any(dep => dep != null && dep.instantiationMode == TemplateInstantiationMode.Clone);

        internal void BindScene(SceneAsset scene)
        {
            if (templateScene != scene)
            {
                templateScene = scene;
                dependencies = Array.Empty<DependencyInfo>();
                UpdateDependencies();
            }
        }

        internal bool UpdateDependencies()
        {
            if (!isValid)
            {
                dependencies = Array.Empty<DependencyInfo>();
                return false;
            }
            var scenePath = GetTemplateScenePath();
            if (string.IsNullOrEmpty(scenePath))
            {
                dependencies = Array.Empty<DependencyInfo>();
                return false;
            }
            Stubs.Ignored("SceneTemplateAsset.UpdateDependencies", "scene dependency scanning for SceneTemplateAsset is not implemented; existing dependencies are kept");
            return false;
        }

        internal static bool IsValidPipeline(MonoScript script)
        {
            if (script == null) return false;
            var type = script.GetClass();
            return type != null && typeof(ISceneTemplatePipeline).IsAssignableFrom(type);
        }

        internal ISceneTemplatePipeline CreatePipeline()
        {
            if (!IsValidPipeline(templatePipeline)) return null;
            var type = templatePipeline.GetClass();
            if (type == null) return null;
            return Activator.CreateInstance(type) as ISceneTemplatePipeline;
        }

        internal string GetTemplateScenePath()
        {
            if (!templateScene) return null;
            return AssetDatabase.GetAssetPath(templateScene.GetInstanceID());
        }
    }
}
