using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditorInternal
{
    /// <summary>
    /// InternalEditorUtility members that editor scripts use, as the Unity 6000.0.71f1 Editor has
    /// them (tests/projects/editorinternals).
    /// </summary>
    public partial class InternalEditorUtility
    {
        /// <summary>Whether a standalone script reload requested through
        /// <see cref="EditorUtility.RequestScriptReload"/> is pending (Unity 6000.0.71f1,
        /// tests/projects/scriptreload).</summary>
        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        internal static bool IsScriptReloadRequested() => EditorApplication.IsScriptReloadRequested();

        [Unbound.EditorFaithful("Unbound has no editor views to repaint (as the batch-mode Editor)")]
        public static void RepaintAllViews() { }

        /// <summary>Whether <paramref name="target"/> is classified as a mobile/integrated-GPU
        /// platform in Unity 6000.0.71f1 (tests/projects/editordialogstags mobile.*).</summary>
        [Unbound.ImplementedIn(Compat.EditorDialogsTagsFamily)]
        public static bool IsMobilePlatform(BuildTarget target)
        {
            if (!Compat.EditorDialogsTagsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.IsMobilePlatform");
                return false;
            }
            return target is BuildTarget.iOS or BuildTarget.Android or BuildTarget.tvOS
                or BuildTarget.EmbeddedLinux or BuildTarget.QNX or BuildTarget.VisionOS or BuildTarget.Kepler;
        }

        internal static bool s_WarnedRevision;

        /// <summary>The release with its build revision, as the Editor of the release states it
        /// ("6000.0.71f1 (907bc2d768b5)"). Without a known revision (no Hub modules.json beside the
        /// Editor, and none in the project's version file) the release alone, said once.</summary>
        public static string GetFullUnityVersion()
        {
            string version = UnityEngine.ProjectInfo.UnityVersion;
            string revision = UnityEngine.ProjectInfo.UnityRevision;
            if (!string.IsNullOrEmpty(revision)) return version + " (" + revision + ")";
            if (!s_WarnedRevision)
            {
                s_WarnedRevision = true;
                Debug.LogError($"Unbound: the build revision of Unity {version} is not known (no Hub modules.json beside an installed {version} Editor and none for {version} in ProjectSettings/ProjectVersion.txt): InternalEditorUtility.GetFullUnityVersion answers the release without it, so code that reads the revision out of it (as the performance testing package does) will fail.");
            }
            return version;
        }

        /// <summary>The release digits and build revision as a <see cref="Version"/>.</summary>
        public static Version GetUnityVersion()
        {
            var version = new Version(GetUnityVersionDigits());
            return new Version(version.Major, version.Minor, version.Build, GetUnityRevision());
        }

        /// <summary>The release without its stage and build ("6000.0.71").</summary>
        public static string GetUnityVersionDigits()
        {
            string version = UnityEngine.ProjectInfo.UnityVersion ?? "";
            int end = 0, dots = 0;
            while (end < version.Length && (char.IsDigit(version[end]) || version[end] == '.' && ++dots < 3)) end++;
            return version.Substring(0, end);
        }

        /// <summary>The release ("6000.0.71f1").</summary>
        public static string GetUnityDisplayVersion() => UnityEngine.ProjectInfo.UnityVersion;

        /// <summary>The release and its build numbers ("6000.0.71f1.8720.19091").</summary>
        public static string GetUnityDisplayVersionVerbose()
        {
            var facts = BuildFacts(nameof(GetUnityDisplayVersionVerbose));
            return facts == null ? GetUnityDisplayVersion() : GetUnityDisplayVersion() + "." + facts.VerboseBuild;
        }

        /// <summary>The build revision ("907bc2d768b5"), as in <see cref="GetFullUnityVersion"/>;
        /// empty when it is not known.</summary>
        public static string GetUnityBuildHash()
        {
            string revision = UnityEngine.ProjectInfo.UnityRevision;
            if (string.IsNullOrEmpty(revision) && s_UnmeasuredBuildFacts.Add(nameof(GetUnityBuildHash)))
                Debug.LogError($"Unbound: the build revision of Unity {UnityEngine.ProjectInfo.UnityVersion} is not known (no Hub modules.json beside an installed Editor of it and none in ProjectSettings/ProjectVersion.txt): InternalEditorUtility.GetUnityBuildHash answers empty.");
            return revision ?? "";
        }

        public static string GetUnityBuildBranch() => BuildFacts(nameof(GetUnityBuildBranch))?.Branch ?? "";

        public static int GetUnityRevision() => BuildFacts(nameof(GetUnityRevision))?.Revision ?? 0;

        /// <summary>The build's date, in seconds since 1970.</summary>
        public static int GetUnityVersionDate() => BuildFacts(nameof(GetUnityVersionDate))?.Date ?? 0;

        public static string GetUnityProductName() => BuildFacts(nameof(GetUnityProductName))?.ProductName ?? "";

        public static string GetUnityCopyright() => BuildFacts(nameof(GetUnityCopyright))?.Copyright ?? "";

        internal static readonly HashSet<string> s_UnmeasuredBuildFacts = new HashSet<string>();

        /// <summary>The release family's build facts; for a family without them an error, once per
        /// member, and null (the members answer empty or 0).</summary>
        static Unbound.Runtime.Compat.EditorBuildFacts BuildFacts(string member)
        {
            var facts = Unbound.Runtime.Compat.EditorBuild;
            if (facts == null && s_UnmeasuredBuildFacts.Add(member))
                Debug.LogError($"Unbound: InternalEditorUtility.{member} is not measured for Unity {UnityEngine.ProjectInfo.UnityVersion}: it answers empty (or 0).");
            return facts;
        }

        // The Inspector's expanded state: one for all objects of a type (a script's class is its
        // type), expanded until collapsed; a material has its own, collapsed until expanded. It
        // lasts for the session (the Editor also keeps it in the project's Library: not done).
        static readonly Dictionary<Type, bool> s_ExpandedTypes = new Dictionary<Type, bool>();

        internal static void ClearExpandedDomainTypes(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null || s_ExpandedTypes.Count == 0) return;
            List<Type> stale = null;
            foreach (var key in s_ExpandedTypes.Keys)
                if (Unbound.Runtime.GameDomain.BelongsTo(key, oldContext))
                    (stale ??= new List<Type>()).Add(key);
            if (stale != null)
                foreach (var key in stale) s_ExpandedTypes.Remove(key);
        }
        static readonly Dictionary<int, bool> s_ExpandedMaterials = new Dictionary<int, bool>();

        /// <summary>Whether the Inspector shows an object's section open; false without an object.</summary>
        public static bool GetIsInspectorExpanded(Object obj)
        {
            if (obj == null) return false;
            if (obj is Material) return s_ExpandedMaterials.TryGetValue(obj.GetInstanceID(), out bool material) && material;
            return !s_ExpandedTypes.TryGetValue(obj.GetType(), out bool expanded) || expanded;
        }

        public static void SetIsInspectorExpanded(Object obj, bool isExpanded)
        {
            if (obj == null) return;
            if (obj is Material) s_ExpandedMaterials[obj.GetInstanceID()] = isExpanded;
            else s_ExpandedTypes[obj.GetType()] = isExpanded;
        }

        /// <summary>A layer mask from a mask over the named layers in order (the layer popups'):
        /// bit n is the n-th named layer; bits past the last one name nothing.</summary>
        public static LayerMask ConcatenatedLayersMaskToLayerMask(int concatenatedLayersMask)
        {
            int mask = 0, index = 0;
            var names = Unbound.Runtime.TagManager.Layers;
            for (int layer = 0; layer < names.Length && layer < 32; layer++)
            {
                if (string.IsNullOrEmpty(names[layer])) continue;
                if ((concatenatedLayersMask & (1 << index)) != 0) mask |= 1 << layer;
                index++;
            }
            return mask;
        }

        /// <summary>The mask over the named layers of a layer mask; a layer without a name counts
        /// as the named layer before it.</summary>
        public static int LayerMaskToConcatenatedLayersMask(LayerMask mask)
        {
            int concatenated = 0, index = -1, value = mask.value;
            var names = Unbound.Runtime.TagManager.Layers;
            for (int layer = 0; layer < 32; layer++)
            {
                if (layer < names.Length && !string.IsNullOrEmpty(names[layer])) index++;
                if (index >= 0 && (value & (1 << layer)) != 0) concatenated |= 1 << index;
            }
            return concatenated;
        }

        /// <summary>Whether the texture assigned to <paramref name="propName"/> on <paramref name="material"/>
        /// is used as a normal map (<paramref name="flaggedAsNormal"/> or <c>"_BumpMap"</c>) and has a
        /// persistent <see cref="TextureImporter"/> whose type is not <see cref="TextureImporterType.NormalMap"/>
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/materialeditorfields bump.*).</summary>
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static bool BumpMapTextureNeedsFixingInternal(Material material, string propName, bool flaggedAsNormal)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.BumpMapTextureNeedsFixingInternal");
                return default;
            }
            if (material == null) throw new ArgumentNullException(nameof(material));
            if (!flaggedAsNormal && propName != "_BumpMap") return false;
            if (string.IsNullOrEmpty(propName)) return false;
            var tex = material.GetTexture(propName);
            if (tex == null) return false;
            var path = AssetDatabase.GetAssetPath(tex);
            if (string.IsNullOrEmpty(path)) return false;
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null) return false;
            return importer.textureType != TextureImporterType.NormalMap;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static bool BumpMapTextureNeedsFixing(MaterialProperty prop)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.BumpMapTextureNeedsFixing");
                return default;
            }
            if (prop.type != MaterialProperty.PropType.Texture) return false;
            bool hintIfNormal = (prop.flags & MaterialProperty.PropFlags.Normal) != 0;
            foreach (Material material in prop.targets)
                if (BumpMapTextureNeedsFixingInternal(material, prop.name, hintIfNormal))
                    return true;
            return false;
        }

        /// <summary>Marks the texture asset assigned to <paramref name="propName"/> on <paramref name="material"/>
        /// as a <see cref="TextureImporterType.NormalMap"/> and reimports it (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/materialeditorfields bump.fixTarget.*).</summary>
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void FixNormalmapTextureInternal(Material material, string propName)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.FixNormalmapTextureInternal");
                return;
            }
            if (material == null) throw new ArgumentNullException(nameof(material));
            if (string.IsNullOrEmpty(propName)) return;
            var tex = material.GetTexture(propName);
            if (tex == null) return;
            var path = AssetDatabase.GetAssetPath(tex);
            if (string.IsNullOrEmpty(path)) return;
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null || importer.textureType == TextureImporterType.NormalMap) return;
            importer.textureType = TextureImporterType.NormalMap;
            importer.SaveAndReimport();
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static void FixNormalmapTexture(MaterialProperty prop)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.FixNormalmapTexture");
                return;
            }
            foreach (Material material in prop.targets)
                FixNormalmapTextureInternal(material, prop.name);
        }
    }
}
