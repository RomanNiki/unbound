using System;
using System.IO;
using Unbound.Runtime;

namespace UnityEditor
{
    internal enum ScriptTemplate
    {
        CSharp_NewBehaviourScript = 0,
        CSharp_NewPlayableBehaviour = 1,
        Shader_NewSurfaceShader = 2,
        CSharp_NewSceneTemplatePipelineScript = 3,
        CSharp_NewPlayableAsset = 4,
        CSharp_NewScriptableObjectScript = 5,
        Shader_NewUnlitShader = 6,
        AsmDef_NewEditModeTestAssembly = 7,
        AsmDef_NewTestAssembly = 8,
        AsmDef_NewAssembly = 9,
        AsmRef_NewAssemblyReference = 10,
        CSharp_NewEmptyScript = 11,
        CSharp_NewTestScript = 12,
        Shader_NewImageEffectShader = 13,
        Shader_NewComputeShader = 14,
        Shader_NewRayTracingShader = 15,
        CSharp_NewStateMachineBehaviourScript = 16,
        CSharp_NewSubStateMachineBehaviourScript = 17,
        Count = 18,
    }

    /// <summary>Script template path lookup and selection immutability checks measured on
    /// Unity 6000.0.71f1 (tests/projects/editortoolsutils assetsMenu.*).</summary>
    internal static partial class AssetsMenuUtility
    {
        static readonly string[] s_TemplateFiles6000_0 =
        {
            "1-Scripting__MonoBehaviour Script-NewMonoBehaviourScript.cs.txt",
            "1-Scripting__Playables__Playable Behaviour Script-NewPlayableBehaviour.cs.txt",
            "1-Shader__Standard Surface Shader-NewSurfaceShader.shader.txt",
            "103-Scene__Scene Template Pipeline-NewSceneTemplatePipeline.cs.txt",
            "2-Scripting__Playables__Playable Asset Script-NewPlayableAsset.cs.txt",
            "2-Scripting__ScriptableObject Script-NewScriptableObjectScript.cs.txt",
            "2-Shader__Unlit Shader-NewUnlitShader.shader.txt",
            "20-Scripting__Assembly Definition-NewEditModeTestAssembly.asmdef.txt",
            "21-Scripting__Assembly Definition-NewTestAssembly.asmdef.txt",
            "22-Scripting__Assembly Definition-NewAssembly.asmdef.txt",
            "23-Scripting__Assembly Definition Reference-NewAssemblyReference.asmref.txt",
            "3-Scripting__Empty C# Script-NewEmptyCSharpScript.cs.txt",
            "3-Scripting__MonoBehaviour Script-NewTestScript.cs.txt",
            "3-Shader__Image Effect Shader-NewImageEffectShader.shader.txt",
            "4-Shader__Compute Shader-NewComputeShader.compute.txt",
            "5-Shader__Ray Tracing Shader-NewRayTracingShader.raytrace.txt",
            "6-Scripting__MonoBehaviour Script-NewStateMachineBehaviourScript.cs.txt",
            "6-Scripting__MonoBehaviour Script-NewSubStateMachineBehaviourScript.cs.txt",
        };

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static bool SelectionHasImmutable()
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetsMenuUtility.SelectionHasImmutable");
                return default;
            }
            var objects = Selection.objects;
            if (objects == null) return false;
            for (int i = 0; i < objects.Length; i++)
            {
                var obj = objects[i];
                if (obj == null) continue;
                string path = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(path) && AssetDatabase.IsImmutablePackagePath(path))
                    return true;
            }
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static string GetScriptTemplatePath(ScriptTemplate template)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetsMenuUtility.GetScriptTemplatePath");
                return default;
            }
            int idx = (int)template;
            if (idx < 0 || idx >= s_TemplateFiles6000_0.Length)
                return string.Empty;
            string contents = (EditorApplication.applicationContentsPath ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            return string.IsNullOrEmpty(contents)
                ? "Resources/ScriptTemplates/" + s_TemplateFiles6000_0[idx]
                : contents + "/Resources/ScriptTemplates/" + s_TemplateFiles6000_0[idx];
        }
    }
}
