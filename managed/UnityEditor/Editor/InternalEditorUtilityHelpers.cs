using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;

namespace UnityEditorInternal
{
    public enum DllType
    {
        Unknown = 0,
        Native = 1,
        UnknownManaged = 2,
        ManagedNET35 = 3,
        ManagedNET40 = 4,
        WinMDNative = 5,
        WinMDNET40 = 6,
    }

    /// <summary>Pure scripting, sorting-layer, depth-order, PE/CLR detection, screen-size, and
    /// formatting helpers on <see cref="InternalEditorUtility"/> measured on Unity 6000.0.71f1
    /// (tests/projects/editortoolsutils ieu.*).</summary>
    public partial class InternalEditorUtility
    {
        static int[] s_ExpandedProjectWindowItems = Array.Empty<int>();
        static readonly Regex s_UnityAssemblyRegex = new Regex("^(Unity|UnityEditor|UnityEngine).", RegexOptions.Compiled);

        internal static void ClearDomainState()
        {
            s_ExpandedProjectWindowItems = Array.Empty<int>();
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static string CountToString(ulong count)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.CountToString");
                return default;
            }
            string[] names = { "G", "M", "k", "" };
            float[] magnitudes = { 1000000000.0f, 1000000.0f, 1000.0f, 1.0f };
            int index = 0;
            while (index < 3 && count < (magnitudes[index] / 2.0f))
                index++;
            float result = count / magnitudes[index];
            return result.ToString("0.0", CultureInfo.InvariantCulture.NumberFormat) + names[index];
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static Vector2 PassAndReturnVector2(Vector2 v)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.PassAndReturnVector2");
                return default;
            }
            return v;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static Color32 PassAndReturnColor32(Color32 c)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.PassAndReturnColor32");
                return default;
            }
            return c;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static string GetApplicationExtensionForRuntimePlatform(RuntimePlatform platform)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.GetApplicationExtensionForRuntimePlatform");
                return default;
            }
            return platform switch
            {
                RuntimePlatform.OSXEditor => "app",
                RuntimePlatform.WindowsEditor => "exe",
                _ => string.Empty,
            };
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static bool IsScriptOrAssembly(string filename)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.IsScriptOrAssembly");
                return default;
            }
            if (string.IsNullOrEmpty(filename))
                return false;
            switch (Path.GetExtension(filename).ToLowerInvariant())
            {
                case ".cs":
                    return true;
                case ".dll":
                case ".exe":
                    return IsDotNetDll(filename);
                default:
                    return false;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static IEnumerable<string> GetAllScriptGUIDs()
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.GetAllScriptGUIDs");
                return Array.Empty<string>();
            }
            return AssetDatabase.GetAllAssetPaths()
                .Where(asset => IsScriptOrAssembly(asset) && !asset.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                .Select(asset => AssetDatabase.AssetPathToGUID(asset));
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static bool IsUnityAssembly(Type type)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.IsUnityAssembly");
                return default;
            }
            var assemblyName = type.Assembly.GetName().ToString();
            return s_UnityAssemblyRegex.IsMatch(assemblyName);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static int GetSortingLayerCount()
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.GetSortingLayerCount");
                return default;
            }
            return SortingLayer.s_Layers.Count;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static string GetSortingLayerName(int index)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.GetSortingLayerName");
                return default;
            }
            if (index < 0 || index >= SortingLayer.s_Layers.Count)
                return "<unknown layer>";
            return SortingLayer.s_Layers[index].Name;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static int GetSortingLayerUniqueID(int index)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.GetSortingLayerUniqueID");
                return default;
            }
            if (index < 0 || index >= SortingLayer.s_Layers.Count)
                return 0;
            return SortingLayer.s_Layers[index].Id;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static string GetSortingLayerNameFromUniqueID(int id)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.GetSortingLayerNameFromUniqueID");
                return default;
            }
            return SortingLayer.IDToName(id);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static bool GetSortingLayerLocked(int index)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.GetSortingLayerLocked");
                return default;
            }
            if (index < 0 || index >= SortingLayer.s_Layers.Count)
                return false;
            return SortingLayer.s_Layers[index].Locked;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static bool IsSortingLayerDefault(int index)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.IsSortingLayerDefault");
                return default;
            }
            return index >= 0 && index < SortingLayer.s_Layers.Count && SortingLayer.s_Layers[index].Id == 0;
        }

        internal static string[] sortingLayerNames
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.sortingLayerNames");
                    return Array.Empty<string>();
                }
                var list = SortingLayer.s_Layers;
                var result = new string[list.Count];
                for (int i = 0; i < list.Count; i++) result[i] = list[i].Name;
                return result;
            }
        }

        internal static int[] sortingLayerUniqueIDs
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.sortingLayerUniqueIDs");
                    return Array.Empty<int>();
                }
                var list = SortingLayer.s_Layers;
                var result = new int[list.Count];
                for (int i = 0; i < list.Count; i++) result[i] = list[i].Id;
                return result;
            }
        }

        public static int[] expandedProjectWindowItems
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.expandedProjectWindowItems");
                    return Array.Empty<int>();
                }
                return (int[])s_ExpandedProjectWindowItems.Clone();
            }
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            set
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.expandedProjectWindowItems");
                    return;
                }
                s_ExpandedProjectWindowItems = value == null || value.Length == 0
                    ? Array.Empty<int>()
                    : (int[])value.Clone();
            }
        }

        public static float defaultScreenWidth
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.defaultScreenWidth");
                    return default;
                }
                return PlayerSettings.defaultScreenWidth;
            }
        }

        public static float defaultScreenHeight
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.defaultScreenHeight");
                    return default;
                }
                return PlayerSettings.defaultScreenHeight;
            }
        }

        static int ReadProjectSettingsInt(string key, int fallback)
        {
            var body = SettingsAssets.ReadBody("ProjectSettings");
            if (body == null) return fallback;
            var node = body.Get(key);
            return node != null && int.TryParse(node.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
        }

        public static float defaultWebScreenWidth
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.defaultWebScreenWidth");
                    return default;
                }
                return ReadProjectSettingsInt("defaultScreenWidthWeb", 960);
            }
        }

        public static float defaultWebScreenHeight
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.defaultWebScreenHeight");
                    return default;
                }
                return ReadProjectSettingsInt("defaultScreenHeightWeb", 600);
            }
        }

        public static float remoteScreenWidth
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.remoteScreenWidth");
                    return default;
                }
                return 0f;
            }
        }

        public static float remoteScreenHeight
        {
            [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
            get
            {
                if (!Compat.EditorToolsUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.remoteScreenHeight");
                    return default;
                }
                return 0f;
            }
        }

        [Obsolete("RequestScriptReload has been deprecated. Use UnityEditor.EditorUtility.RequestScriptReload instead (UnityUpgradable) -> [UnityEditor] UnityEditor.EditorUtility.RequestScriptReload(*)")]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void RequestScriptReload()
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.RequestScriptReload");
                return;
            }
            EditorUtility.RequestScriptReload();
        }

        /// <summary>Compares the depth/sibling order of two transforms as Unity 6000.0.71f1 does
        /// (tests/projects/editortoolsutils ieu.depth.*): returns -1 when <paramref name="lhs"/> is
        /// an ancestor of <paramref name="rhs"/>, +1 when <paramref name="rhs"/> is an ancestor of
        /// <paramref name="lhs"/>, sibling order when they share a non-null ancestor at equal depth,
        /// and 0 otherwise.</summary>
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static int DetermineDepthOrder(Transform lhs, Transform rhs)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.DetermineDepthOrder");
                return default;
            }
            if (lhs == null || rhs == null || lhs == rhs)
                return 0;

            for (var p = rhs.parent; p != null; p = p.parent)
                if (p == lhs) return -1;
            for (var p = lhs.parent; p != null; p = p.parent)
                if (p == rhs) return 1;

            var l = lhs;
            var r = rhs;
            while (l != null && r != null)
            {
                var lp = l.parent;
                var rp = r.parent;
                if (lp == rp)
                {
                    if (lp == null) return 0;
                    return l.GetSiblingIndex().CompareTo(r.GetSiblingIndex());
                }
                l = lp;
                r = rp;
            }
            return 0;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static DllType DetectDotNetDll(string path)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.DetectDotNetDll");
                return default;
            }
            if (string.IsNullOrEmpty(path))
                return DllType.Native;
            if (!File.Exists(path))
                return DllType.Unknown;
            try
            {
                using var stream = File.OpenRead(path);
                using var pe = new PEReader(stream);
                if (pe.PEHeaders.CorHeader == null || !pe.HasMetadata)
                    return DllType.Native;
                var md = pe.GetMetadataReader();
                string ver = md.MetadataVersion ?? string.Empty;
                bool isWinMd = ver.StartsWith("WindowsRuntime", StringComparison.OrdinalIgnoreCase);
                if (isWinMd)
                {
                    return ver.IndexOf("CLR;v4.", StringComparison.OrdinalIgnoreCase) >= 0
                        ? DllType.WinMDNET40
                        : DllType.WinMDNative;
                }
                if (ver.StartsWith("v4.", StringComparison.OrdinalIgnoreCase))
                    return DllType.ManagedNET40;
                if (ver.StartsWith("v1.", StringComparison.OrdinalIgnoreCase) || ver.StartsWith("v2.", StringComparison.OrdinalIgnoreCase))
                    return DllType.ManagedNET35;
                return DllType.UnknownManaged;
            }
            catch
            {
                return DllType.Native;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static bool IsDotNetDll(string path)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.IsDotNetDll");
                return default;
            }
            var t = DetectDotNetDll(path);
            return t == DllType.ManagedNET35 || t == DllType.ManagedNET40
                || t == DllType.UnknownManaged || t == DllType.WinMDNET40;
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static bool IsDotNet4Dll(string path)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.IsDotNet4Dll");
                return default;
            }
            var dllType = DetectDotNetDll(path);
            switch (dllType)
            {
                case DllType.Unknown:
                case DllType.Native:
                case DllType.UnknownManaged:
                case DllType.ManagedNET35:
                    return false;
                case DllType.ManagedNET40:
                case DllType.WinMDNative:
                case DllType.WinMDNET40:
                    return true;
                default:
                    throw new Exception(string.Format("Unknown dll type: {0}", dllType));
            }
        }
    }
}
