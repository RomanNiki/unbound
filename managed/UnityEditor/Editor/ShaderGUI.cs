using System;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>A shader's material inspector (its <c>CustomEditor</c>). Non-visual helpers
    /// (<see cref="FindProperty"/>, <see cref="AssignNewShaderToMaterial"/>, <see cref="OnClosed"/>)
    /// and inspector delegation match Unity 6000.0.71f1 (tests/projects/editorguihelpers).</summary>
    public abstract partial class ShaderGUI
    {
        protected ShaderGUI() { }

        static bool Measured(string member)
        {
            if (Compat.EditorGuiHelpersMeasured) return true;
            Stubs.NotImplemented("UnityEditor.ShaderGUI." + member);
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public virtual void OnGUI(MaterialEditor materialEditor, MaterialProperty[] properties)
        {
            if (!Measured(nameof(OnGUI))) return;
            materialEditor.PropertiesDefaultGUI(properties);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public virtual void OnMaterialPreviewGUI(MaterialEditor materialEditor, Rect r, GUIStyle background)
        {
            if (!Measured(nameof(OnMaterialPreviewGUI))) return;
            materialEditor.DefaultPreviewGUI(r, background);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public virtual void OnMaterialInteractivePreviewGUI(MaterialEditor materialEditor, Rect r, GUIStyle background)
        {
            if (!Measured(nameof(OnMaterialInteractivePreviewGUI))) return;
            materialEditor.DefaultPreviewGUI(r, background);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public virtual void OnMaterialPreviewSettingsGUI(MaterialEditor materialEditor)
        {
            if (!Measured(nameof(OnMaterialPreviewSettingsGUI))) return;
            materialEditor.DefaultPreviewSettingsGUI();
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public virtual void OnClosed(Material material)
        {
            Measured(nameof(OnClosed));
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public virtual void AssignNewShaderToMaterial(Material material, Shader oldShader, Shader newShader)
        {
            if (!Measured(nameof(AssignNewShaderToMaterial))) return;
            material.shader = newShader;
        }

        /// <summary>Brings a material's keywords, render states and flags in line with its
        /// properties.</summary>
        [Unbound.EditorFaithful("Unity's base implementation does nothing")]
        public virtual void ValidateMaterial(Material material) { }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        protected static MaterialProperty FindProperty(string propertyName, MaterialProperty[] properties) =>
            FindProperty(propertyName, properties, true);

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        protected static MaterialProperty FindProperty(string propertyName, MaterialProperty[] properties, bool propertyIsMandatory)
        {
            if (!Measured(nameof(FindProperty))) return default;
            for (int i = 0; i < properties.Length; i++)
                if (properties[i] != null && properties[i].name == propertyName)
                    return properties[i];

            if (propertyIsMandatory)
                throw new ArgumentException("Could not find MaterialProperty: '" + propertyName + "', Num properties: " + properties.Length);
            return null;
        }
    }

    internal static partial class ShaderGUIUtility
    {
        static Type ExtractCustomEditorType(string customEditorName)
        {
            if (string.IsNullOrEmpty(customEditorName))
                return null;

            string unityEditorFullName = "UnityEditor." + customEditorName;
            foreach (var type in TypeCache.GetTypesDerivedFrom<ShaderGUI>())
            {
                if (type.FullName.Equals(customEditorName, StringComparison.Ordinal) ||
                    type.FullName.Equals(unityEditorFullName, StringComparison.Ordinal))
                    return typeof(ShaderGUI).IsAssignableFrom(type) ? type : null;
            }
            return null;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        internal static ShaderGUI CreateShaderGUI(string customEditorName)
        {
            if (!Compat.EditorGuiHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderGUIUtility.CreateShaderGUI");
                return default;
            }
            Type customEditorType = ExtractCustomEditorType(customEditorName);
            return customEditorType != null ? Activator.CreateInstance(customEditorType) as ShaderGUI : null;
        }
    }
}
