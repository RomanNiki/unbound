using UnityEditor.AssetImporters;

namespace UnityEditor.UIElements.StyleSheets
{
    /// <summary>
    /// Built-in Editor ScriptedImporter for <c>.uss</c> style sheets (Unity 6000.0.71f1:
    /// <c>tests/projects/importerpick</c>, <c>tests/projects/scenesave</c> <c>label-metas</c>,
    /// <c>tests/projects/uitkimporters</c>). Unbound imports <c>.uss</c> files through
    /// <see cref="Unbound.UIElements.UiImporters"/> and exposes this importer class and its
    /// <see cref="disableValidation"/> setting for <see cref="AssetImporter.GetAtPath"/>,
    /// <see cref="AssetDatabase"/> importer queries, <see cref="SerializedObject"/> editing, and
    /// <c>.meta</c> saves.
    /// </summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute]
    [global::UnityEngine.@HelpURLAttribute("UIE-USS")]
    [global::UnityEditor.AssetImporters.@ScriptedImporterAttribute(12, "uss", 1100)]
    internal unsafe partial class StyleSheetImporter : global::UnityEditor.AssetImporters.ScriptedImporter
    {
        public bool disableValidation;
        internal bool isWhitelisted;

        public StyleSheetImporter() { }

        public override void OnImportAsset(global::UnityEditor.AssetImporters.AssetImportContext ctx) =>
            global::Unbound.Runtime.Stubs.NotImplemented("UnityEditor.UIElements.StyleSheets.StyleSheetImporter.OnImportAsset");

        internal bool IsWhiteListed(global::UnityEditor.AssetImporters.AssetImportContext ctx)
        {
            global::Unbound.Runtime.Stubs.NotImplemented("UnityEditor.UIElements.StyleSheets.StyleSheetImporter.IsWhiteListed");
            return default;
        }
    }

    /// <summary>
    /// Built-in Editor ScriptedImporter for <c>.tss</c> theme style sheets (Unity 6000.0.71f1:
    /// <c>tests/projects/uitkimporters</c>).
    /// </summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute]
    [global::UnityEngine.@HelpURLAttribute("UIE-tss")]
    [global::UnityEditor.AssetImporters.@ScriptedImporterAttribute(9, "tss", 1101)]
    internal unsafe partial class ThemeStyleSheetImporter : StyleSheetImporter
    {
        public ThemeStyleSheetImporter() { }

        public override void OnImportAsset(global::UnityEditor.AssetImporters.AssetImportContext ctx) =>
            global::Unbound.Runtime.Stubs.NotImplemented("UnityEditor.UIElements.StyleSheets.ThemeStyleSheetImporter.OnImportAsset");
    }
}

namespace UnityEditor.UIElements
{
    /// <summary>
    /// Built-in Editor ScriptedImporter for <c>.uxml</c> visual tree assets (Unity 6000.0.71f1:
    /// <c>tests/projects/uitkimporters</c>).
    /// </summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute]
    [global::UnityEngine.@HelpURLAttribute("UIE-VisualTree-landing")]
    [global::UnityEditor.AssetImporters.@ScriptedImporterAttribute(22, "uxml", 1102)]
    internal unsafe partial class UIElementsViewImporter : global::UnityEditor.AssetImporters.ScriptedImporter
    {
        public UIElementsViewImporter() { }

        public override void OnImportAsset(global::UnityEditor.AssetImporters.AssetImportContext args) =>
            global::Unbound.Runtime.Stubs.NotImplemented("UnityEditor.UIElements.UIElementsViewImporter.OnImportAsset");
    }
}
