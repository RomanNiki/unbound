#pragma warning disable CS0618 // Obsolete EditorUtility wrappers intentionally delegate to obsolete PrefabUtility/EditorUtility APIs.
using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    [Flags]
    public enum EditorSelectedRenderState
    {
        Hidden = 0,
        Wireframe = 1,
        Highlight = 2,
    }

    public enum TextureCompressionQuality
    {
        Fast = 0,
        Normal = 50,
        Best = 100,
    }

    /// <summary>
    /// Resolves the active Play-mode UI tint from <see cref="PrefColor"/> <c>"Playmode tint"</c>
    /// (default <c>(0.8, 0.8, 0.8, 1)</c> in Play mode, <see cref="Color.white"/> in Edit mode),
    /// matching Unity 6000.0.71f1 (<c>tests/projects/editorutilsprogram</c>).
    /// </summary>
    [InitializeOnLoad]
    internal static partial class PlayModeTintResolver
    {
        const string k_PlayModeTintPrefKey = "Playmode tint";
        static PrefColor s_PlayModeTintPref = new PrefColor(k_PlayModeTintPrefKey, 0.8f, 0.8f, 0.8f, 1f);
        static Color s_ActiveTint = Color.white;
        static bool s_Subscribed;
        static Action<Color> s_ActivePlayModeTintChanged;

        static void EnsureSubscribed()
        {
            if (s_Subscribed || !Compat.EditorUtilsProgramMeasured) return;
            s_Subscribed = true;
            s_ActiveTint = ComputeTint();
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorPrefs.onValueWasUpdated += OnEditorPrefChanged;
        }

        public static Color activePlayModeTint
        {
            get
            {
                if (!Compat.EditorUtilsProgramMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.PlayModeTintResolver.activePlayModeTint");
                    return default;
                }
                EnsureSubscribed();
                return s_ActiveTint;
            }
            private set
            {
                if (s_ActiveTint != value)
                {
                    s_ActiveTint = value;
                    s_ActivePlayModeTintChanged?.Invoke(value);
                }
            }
        }

        public static event Action<Color> activePlayModeTintChanged
        {
            add
            {
                if (!Compat.EditorUtilsProgramMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.PlayModeTintResolver.activePlayModeTintChanged");
                    return;
                }
                EnsureSubscribed();
                s_ActivePlayModeTintChanged += value;
            }
            remove
            {
                if (!Compat.EditorUtilsProgramMeasured) return;
                s_ActivePlayModeTintChanged -= value;
            }
        }

        static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            Color newTint = state switch
            {
                PlayModeStateChange.ExitingEditMode => s_PlayModeTintPref.Color,
                PlayModeStateChange.EnteredPlayMode => s_PlayModeTintPref.Color,
                _ => Color.white,
            };
            activePlayModeTint = newTint;
        }

        static void OnEditorPrefChanged(string key)
        {
            if (key == k_PlayModeTintPrefKey)
                activePlayModeTint = ComputeTint();
        }

        static Color ComputeTint() =>
            EditorApplication.isPlayingOrWillChangePlaymode ? s_PlayModeTintPref.Color : Color.white;

        internal static void ResetForTests()
        {
            s_PlayModeTintPref = new PrefColor(k_PlayModeTintPrefKey, 0.8f, 0.8f, 0.8f, 1f);
            s_ActiveTint = ComputeTint();
        }
    }

    /// <summary>
    /// Additional <see cref="EditorUtility"/> helpers measured on Unity 6000.0.71f1
    /// (<c>tests/projects/editorutilsprogram</c>): asset/prefab wrappers, inspector visibility,
    /// batch-mode auto-refresh state, and active play-mode tint.
    /// </summary>
    public partial class EditorUtility
    {
        public static Color activePlayModeTint
        {
            get
            {
                if (!Compat.EditorUtilsProgramMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorUtility.activePlayModeTint");
                    return default;
                }
                return PlayModeTintResolver.activePlayModeTint;
            }
        }

        [Unbound.EditorFaithful("Unbound never auto-refreshes assets on a timer, matching batch-mode Unity 6000.0.71f1 (tests/projects/editorutilsprogram)")]
        internal static bool IsAutoRefreshEnabled()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.IsAutoRefreshEnabled");
                return default;
            }
            return false;
        }

        [Obsolete("Use AssetDatabase.GetAssetPath", false)]
        public static string GetAssetPath(Object asset)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.GetAssetPath");
                return default;
            }
            return AssetDatabase.GetAssetPath(asset);
        }

        [Obsolete("Use BuildPipeline.BuildAssetBundle instead")]
        public static bool BuildResourceFile(Object[] selection, string pathName)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.BuildResourceFile");
                return default;
            }
            return false;
        }

        [Obsolete("Use UnityEditor.Compilation.AssemblyBuilder instead", true)]
        public static string[] CompileCSharp(string[] scripts, string[] references, string[] defines, string outputAssembly)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.CompileCSharp");
                return Array.Empty<string>();
            }
            throw new NotSupportedException("CompileCSharp is no longer supported. Use UnityEditor.Compilation.AssemblyBuilder instead.");
        }

        [Obsolete("Use EditorUtility.UnloadUnusedAssetsImmediate instead", false)]
        public static void UnloadUnusedAssets()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.UnloadUnusedAssets");
                return;
            }
            UnloadUnusedAssetsImmediate(true);
        }

        [Obsolete("Use EditorUtility.UnloadUnusedAssetsImmediate instead", false)]
        public static void UnloadUnusedAssetsIgnoreManagedReferences()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.UnloadUnusedAssetsIgnoreManagedReferences");
                return;
            }
            UnloadUnusedAssetsImmediate(false);
        }

        [Obsolete("Use PrefabUtility.InstantiatePrefab", false)]
        public static Object InstantiatePrefab(Object target)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.InstantiatePrefab");
                return default;
            }
            return PrefabUtility.InstantiatePrefab(target);
        }

        [Obsolete("Use PrefabUtility.SaveAsPrefabAsset with a path instead.", false)]
        public static GameObject ReplacePrefab(GameObject go, Object targetPrefab, ReplacePrefabOptions options)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.ReplacePrefab");
                return default;
            }
            return PrefabUtility.ReplacePrefab(go, targetPrefab, options);
        }

        [Obsolete("Use PrefabUtility.SaveAsPrefabAsset or PrefabUtility.SaveAsPrefabAssetAndConnect with a path instead.", false)]
        public static GameObject ReplacePrefab(GameObject go, Object targetPrefab)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.ReplacePrefab");
                return default;
            }
            return PrefabUtility.ReplacePrefab(go, targetPrefab, ReplacePrefabOptions.Default);
        }

        [Obsolete("This method does nothing. Use PrefabUtility.RevertPrefabInstance.", false)]
        public static bool ReconnectToLastPrefab(GameObject go)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.ReconnectToLastPrefab");
                return default;
            }
            return false;
        }

        [Obsolete("Use PrefabUtility.GetPrefabAssetType and PrefabUtility.GetPrefabInstanceStatus to get the full picture about Prefab types.", false)]
        public static PrefabType GetPrefabType(Object target)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.GetPrefabType");
                return default;
            }
            return PrefabUtility.GetPrefabType(target);
        }

        [Obsolete("Use PrefabUtility.GetCorrespondingObjectFromSource.", false)]
        public static Object GetPrefabParent(Object source)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.GetPrefabParent");
                return default;
            }
            return PrefabUtility.GetCorrespondingObjectFromSource(source);
        }

        [Obsolete("Use PrefabUtility.GetOutermostPrefabInstanceRoot if source is a Prefab instance or source.transform.root.gameObject if source is a Prefab Asset object.", false)]
        public static GameObject FindPrefabRoot(GameObject source)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.FindPrefabRoot");
                return default;
            }
            return PrefabUtility.FindPrefabRoot(source);
        }

        internal static bool IsHiddenInInspector(Editor editor)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.IsHiddenInInspector");
                return default;
            }
            if (!editor || editor.hideInspector)
                return true;

            if (editor.target == null && editor.serializedObject?.FindProperty("m_Script") != null)
                return false;

            if (editor.inspectorMode != InspectorMode.Normal)
                return false;

            return IsHiddenInInspector(editor.target);
        }

        internal static bool IsHiddenInInspector(Object target)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.IsHiddenInInspector");
                return default;
            }
            if (!target)
                return true;

            return (target.hideFlags & HideFlags.HideInInspector) == HideFlags.HideInInspector;
        }

        /// <summary>Validates whether <paramref name="yaml"/> passes Unity's YAML flow-delimiter check
        /// (measured on Unity 6000.0.71f1 across 30 cases: tests/projects/editortoolsutils eu.yaml.*).</summary>
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static bool IsValidUnityYAML(string yaml)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.IsValidUnityYAML");
                return default;
            }
            if (string.IsNullOrEmpty(yaml))
                return false;
            return ValidateYamlFlowDelimiters(yaml);
        }

        static bool ValidateYamlFlowDelimiters(string text)
        {
            var expectedClosing = new Stack<char>();
            char quote = '\0';
            bool escape = false;
            int lineStart = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\n')
                {
                    lineStart = i + 1;
                    if (quote == '"') escape = false;
                    continue;
                }
                if (quote != '\0')
                {
                    if (quote == '"')
                    {
                        if (escape) escape = false;
                        else if (c == '\\') escape = true;
                        else if (c == '"') quote = '\0';
                    }
                    else if (c == '\'')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '\'') i++;
                        else quote = '\0';
                    }
                    continue;
                }
                if (c == '#' && (i == lineStart || text[i - 1] == ' ' || text[i - 1] == '\t'))
                {
                    while (i < text.Length && text[i] != '\n') i++;
                    lineStart = i + 1;
                    continue;
                }
                if ((c == '\'' || c == '"') && IsYamlScalarStart(text, i))
                {
                    quote = c;
                    escape = false;
                }
                else if (c == '{')
                {
                    expectedClosing.Push('}');
                }
                else if (c == '[')
                {
                    expectedClosing.Push(']');
                }
                else if (c == '}' || c == ']')
                {
                    if (expectedClosing.Count > 0)
                    {
                        if (expectedClosing.Pop() != c)
                            return false;
                    }
                }
            }
            return expectedClosing.Count == 0;
        }

        static bool IsYamlScalarStart(string text, int index)
        {
            if (index == 0) return true;
            char prev = text[index - 1];
            return prev == ' ' || prev == '\t' || prev == '\r' || prev == '\n'
                || prev == ':' || prev == ',' || prev == '[' || prev == '{' || prev == '-';
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static Object[] CollectDeepHierarchy(Object[] roots)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.CollectDeepHierarchy");
                return Array.Empty<Object>();
            }
            if (roots == null || roots.Length == 0)
                return Array.Empty<Object>();

            var result = new List<Object>();
            var seen = new HashSet<Object>();
            var queue = new Queue<GameObject>();

            void EnqueueGameObject(GameObject go)
            {
                if (go == null || !seen.Add(go)) return;
                result.Add(go);
                queue.Enqueue(go);
            }

            for (int i = 0; i < roots.Length; i++)
            {
                var obj = roots[i];
                if (obj == null) continue;
                if (obj is GameObject go)
                {
                    EnqueueGameObject(go);
                }
                else if (obj is Component comp)
                {
                    EnqueueGameObject(comp.gameObject);
                }
                else if (seen.Add(obj))
                {
                    result.Add(obj);
                }
            }

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var comps = current.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    var c = comps[i];
                    if (c != null && seen.Add(c))
                        result.Add(c);
                }
                var t = current.transform;
                if (t != null)
                {
                    int childCount = t.childCount;
                    for (int i = 0; i < childCount; i++)
                    {
                        var child = t.GetChild(i);
                        if (child != null)
                            EnqueueGameObject(child.gameObject);
                    }
                }
            }

            return result.ToArray();
        }

        [Unbound.EditorFaithful("headless/batch Unbound has no scene view animated-material preview")]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void SetCameraAnimateMaterials(Camera camera, bool animate)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.SetCameraAnimateMaterials");
                return;
            }
            if (camera == null) throw new ArgumentNullException(nameof(camera));
        }

        [Unbound.EditorFaithful("headless/batch Unbound has no scene view animated-material preview")]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void SetCameraAnimateMaterialsTime(Camera camera, float time)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.SetCameraAnimateMaterialsTime");
                return;
            }
            if (camera == null) throw new ArgumentNullException(nameof(camera));
        }

        [Unbound.EditorFaithful("headless/batch Unbound has no scene view selection wireframe/highlight")]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void SetSelectedRenderState(Renderer renderer, EditorSelectedRenderState renderState)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.SetSelectedRenderState");
                return;
            }
        }

        [Obsolete("Use EditorUtility.SetSelectedRenderState", false)]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void SetSelectedWireframeHidden(Renderer renderer, bool enabled)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.SetSelectedWireframeHidden");
                return;
            }
            SetSelectedRenderState(renderer,
                enabled
                    ? EditorSelectedRenderState.Hidden
                    : EditorSelectedRenderState.Wireframe | EditorSelectedRenderState.Highlight);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static bool WarnPrefab(Object target, string title, string warning, string okButton)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.WarnPrefab");
                return default;
            }
            if (target == null) return true;
            if (!PrefabUtility.IsPartOfPrefabInstance(target))
                return true;
            const string k_PrefabSuffix = "\n\nYou can open the Prefab in Prefab Mode to restructure the Prefab Asset itself, or unpack the Prefab instance to remove its Prefab connection.";
            return DisplayDialog(
                title ?? string.Empty,
                (warning ?? string.Empty) + k_PrefabSuffix,
                okButton ?? string.Empty,
                "Cancel");
        }

        /// <summary>Strips a trailing menu shortcut suffix (<c>" %s"</c>, <c>" #&amp;p"</c>,
        /// <c>" _g"</c>, <c>" ^b"</c>) before trimming trailing spaces, matching Unity 6000.0.71f1
        /// across 21 measured cases (<c>tests/projects/editorgocallbacks</c>).</summary>
        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static string ParseMenuName(string menuName)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.ParseMenuName");
                return default;
            }
            if (string.IsNullOrEmpty(menuName)) return string.Empty;
            int lastSpace = menuName.LastIndexOf(' ');
            if (lastSpace >= 0 && lastSpace + 1 < menuName.Length)
            {
                char c = menuName[lastSpace + 1];
                if (c == '&' || c == '%' || c == '^' || c == '#' || c == '_')
                    menuName = menuName.Substring(0, lastSpace);
            }
            return menuName.TrimEnd(' ');
        }

        /// <summary>Compresses or converts <paramref name="texture"/> in-place to
        /// <paramref name="format"/> with <paramref name="quality"/>, matching Unity 6000.0.71f1
        /// (<c>tests/projects/packageextractcompress</c>).</summary>
        [Unbound.ImplementedIn(Compat.PackageExtractCompressFamily)]
        public static void CompressTexture(Texture2D texture, TextureFormat format, int quality)
        {
            if (!Compat.PackageExtractCompressMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.CompressTexture");
                return;
            }
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            texture.EditorCompress(format, quality);
        }

        [Unbound.ImplementedIn(Compat.PackageExtractCompressFamily)]
        public static void CompressTexture(Texture2D texture, TextureFormat format, TextureCompressionQuality quality) =>
            CompressTexture(texture, format, (int)quality);
    }
}
