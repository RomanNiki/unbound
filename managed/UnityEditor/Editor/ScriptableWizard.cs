using System;
using System.Reflection;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Internal;

namespace UnityEditor
{
    /// <summary>Base class for editor wizard windows, matching Unity 6000.0.71f1
    /// (<c>tests/projects/terrainwizardslayers</c>).</summary>
    [UIFramework(UIFrameworkUsage.IMGUI)]
    public partial class ScriptableWizard : EditorWindow
    {
        GenericInspector m_Inspector;
        string m_HelpString = "";
        string m_ErrorString = "";
        bool m_IsValid = true;
        Vector2 m_ScrollPosition;
        string m_CreateButton = "Create";
        string m_OtherButton = "";

        public ScriptableWizard()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
                Stubs.NotImplemented("UnityEditor.ScriptableWizard.ctor");
        }

        void OnDestroy()
        {
            DestroyImmediate(m_Inspector);
        }

        void InvokeWizardUpdate()
        {
            const BindingFlags kInstanceInvokeFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var method = GetType().GetMethod("OnWizardUpdate", kInstanceInvokeFlags);
            if (method != null)
                method.Invoke(this, null);
        }

        static class Styles
        {
            public const string errorText = "Wizard Error";
        }

        void OnGUI()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
                return;
            EditorGUIUtility.labelWidth = 150;
            GUILayout.Label(m_HelpString, EditorStyles.wordWrappedLabel, GUILayout.ExpandHeight(true));

            m_ScrollPosition = EditorGUILayout.BeginVerticalScrollView(m_ScrollPosition, false, GUI.skin.verticalScrollbar, "OL Box");
            GUIUtility.GetControlID(645789, FocusType.Passive);
            bool modified = DrawWizardGUI();
            EditorGUILayout.EndScrollView();

            GUILayout.BeginVertical();
            if (m_ErrorString != string.Empty)
                GUILayout.Label(m_ErrorString, Styles.errorText, GUILayout.MinHeight(32));
            else
                GUILayout.Label(string.Empty, GUILayout.MinHeight(32));
            GUILayout.FlexibleSpace();

            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            GUI.enabled = m_IsValid;

            const BindingFlags kInstanceInvokeFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            if (m_OtherButton != "" && GUILayout.Button(m_OtherButton, GUILayout.MinWidth(100)))
            {
                MethodInfo method = GetType().GetMethod("OnWizardOtherButton", kInstanceInvokeFlags);
                if (method != null)
                {
                    method.Invoke(this, null);
                    GUIUtility.ExitGUI();
                }
                else
                    Debug.LogError("OnWizardOtherButton has not been implemented in script");
            }

            if (m_CreateButton != "" && GUILayout.Button(m_CreateButton, GUILayout.MinWidth(100)))
            {
                MethodInfo method = GetType().GetMethod("OnWizardCreate", kInstanceInvokeFlags);
                if (method != null)
                    method.Invoke(this, null);
                else
                    Debug.LogError("OnWizardCreate has not been implemented in script");
                Close();
                GUIUtility.ExitGUI();
            }
            GUI.enabled = true;

            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
            if (modified)
                InvokeWizardUpdate();

            GUILayout.Space(8);
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        protected virtual bool DrawWizardGUI()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ScriptableWizard.DrawWizardGUI");
                return default;
            }
            if (m_Inspector == null)
            {
                m_Inspector = CreateInstance<GenericInspector>();
                m_Inspector.hideFlags = HideFlags.HideAndDontSave;
                m_Inspector.InternalSetTargets(new UnityEngine.Object[] { this });
            }
            return m_Inspector.DrawDefaultInspector();
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static T DisplayWizard<T>(string title) where T : ScriptableWizard
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ScriptableWizard.DisplayWizard");
                return default;
            }
            return DisplayWizard<T>(title, "Create", "");
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static T DisplayWizard<T>(string title, string createButtonName) where T : ScriptableWizard
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ScriptableWizard.DisplayWizard");
                return default;
            }
            return DisplayWizard<T>(title, createButtonName, "");
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static T DisplayWizard<T>(string title, string createButtonName, string otherButtonName) where T : ScriptableWizard
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ScriptableWizard.DisplayWizard");
                return default;
            }
            return (T)DisplayWizard(title, typeof(T), createButtonName, otherButtonName);
        }

        [ExcludeFromDocs]
        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static ScriptableWizard DisplayWizard(string title, Type klass, string createButtonName)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ScriptableWizard.DisplayWizard");
                return default;
            }
            return DisplayWizard(title, klass, createButtonName, "");
        }

        [ExcludeFromDocs]
        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static ScriptableWizard DisplayWizard(string title, Type klass)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ScriptableWizard.DisplayWizard");
                return default;
            }
            return DisplayWizard(title, klass, "Create", "");
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static ScriptableWizard DisplayWizard(string title, Type klass, [DefaultValue("\"Create\"")] string createButtonName, [DefaultValue("\"\"")] string otherButtonName)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ScriptableWizard.DisplayWizard");
                return default;
            }
            var wizard = CreateInstance(klass) as ScriptableWizard;
            if (wizard == null)
                return null;
            wizard.m_CreateButton = createButtonName;
            wizard.m_OtherButton = otherButtonName;
            wizard.titleContent = new GUIContent(title);
            wizard.InvokeWizardUpdate();
            wizard.ShowUtility();
            return wizard;
        }

        public string helpString
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.helpString");
                    return default;
                }
                return m_HelpString;
            }
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            set
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.helpString");
                    return;
                }
                var newString = value ?? string.Empty;
                if (m_HelpString != newString)
                {
                    m_HelpString = newString;
                    Repaint();
                }
            }
        }

        public string errorString
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.errorString");
                    return default;
                }
                return m_ErrorString;
            }
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            set
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.errorString");
                    return;
                }
                var newString = value ?? string.Empty;
                if (m_ErrorString != newString)
                {
                    m_ErrorString = newString;
                    Repaint();
                }
            }
        }

        public string createButtonName
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.createButtonName");
                    return default;
                }
                return m_CreateButton;
            }
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            set
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.createButtonName");
                    return;
                }
                var newString = value ?? string.Empty;
                if (m_CreateButton != newString)
                {
                    m_CreateButton = newString;
                    Repaint();
                }
            }
        }

        public string otherButtonName
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.otherButtonName");
                    return default;
                }
                return m_OtherButton;
            }
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            set
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.otherButtonName");
                    return;
                }
                var newString = value ?? string.Empty;
                if (m_OtherButton != newString)
                {
                    m_OtherButton = newString;
                    Repaint();
                }
            }
        }

        public bool isValid
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.isValid");
                    return default;
                }
                return m_IsValid;
            }
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            set
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ScriptableWizard.isValid");
                    return;
                }
                m_IsValid = value;
            }
        }
    }
}
