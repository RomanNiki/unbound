using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    public partial class AssetSettingsProvider : SettingsProvider
    {
        readonly Func<Editor> m_EditorCreator;

        public Editor settingsEditor { get; private set; }

        public AssetSettingsProvider(string settingsWindowPath, Func<Editor> editorCreator,
            IEnumerable<string> keywords = null)
            : base(settingsWindowPath, SettingsScope.Project, keywords)
        {
            m_EditorCreator = editorCreator;
        }

        public AssetSettingsProvider(string settingsWindowPath, Func<Object> settingsGetter)
            : this(settingsWindowPath, () => Editor.CreateEditor(settingsGetter())) { }

        public static AssetSettingsProvider CreateProviderFromAssetPath(string settingsWindowPath,
            string assetPath, IEnumerable<string> keywords = null) =>
            new AssetSettingsProvider(settingsWindowPath,
                () => Editor.CreateEditor(AssetDatabase.LoadAllAssetsAtPath(assetPath)), keywords);

        public static AssetSettingsProvider CreateProviderFromObject(string settingsWindowPath,
            Object settingsObj, IEnumerable<string> keywords = null) =>
            new AssetSettingsProvider(settingsWindowPath, () => Editor.CreateEditor(settingsObj), keywords);

        public static AssetSettingsProvider CreateProviderFromResourcePath(string settingsWindowPath,
            string resourcePath, IEnumerable<string> keywords = null) =>
            new AssetSettingsProvider(settingsWindowPath, () => Editor.CreateEditor(Resources.Load(resourcePath)), keywords);

        public override void OnActivate(string searchContext, VisualElement rootElement)
        {
            DestroyEditor();
            settingsEditor = m_EditorCreator?.Invoke();
            base.OnActivate(searchContext, rootElement);
        }

        public override void OnDeactivate()
        {
            DestroyEditor();
            settingsEditor = null;
            base.OnDeactivate();
        }

        void DestroyEditor()
        {
            if (settingsEditor != null)
                Object.DestroyImmediate(settingsEditor);
        }
    }
}
