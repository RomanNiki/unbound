using System;
using System.Runtime.InteropServices;
using System.Text;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// Non-GUI helpers on <see cref="Unsupported"/> measured against the Unity 6000.0.71f1 Editor
    /// (<c>tests/projects/editorhelpunsupported</c> and <c>tests/projects/editorapi</c>).
    /// Newly measured members gate on <see cref="Compat.EditorUnsupportedMeasured"/> so unmeasured
    /// release families keep reporting <see cref="Stubs.NotImplemented"/>.
    /// </summary>
    public static partial class Unsupported
    {
        static bool s_RegistryValidationDisabled;
        static bool s_UseScriptableRenderPipeline = true;

        [Unbound.EditorFaithful("retail Editor profile, tests/projects/editorapi")]
        public static bool IsDeveloperMode() => false;

        [Unbound.EditorFaithful("retail Editor profile, tests/projects/editorapi")]
        public static bool IsDeveloperBuild() => false;

        [Unbound.EditorFaithful("retail Editor profile, tests/projects/editorhelpunsupported")]
        public static bool IsSourceBuild()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.IsSourceBuild");
                return false;
            }
            return IsSourceBuild(true);
        }

        [Unbound.EditorFaithful("retail Editor profile, tests/projects/editorhelpunsupported")]
        public static bool IsSourceBuild(bool checkHumanControllingUs)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.IsSourceBuild");
                return false;
            }
            return false;
        }

        [Unbound.EditorFaithful("retail Editor profile, tests/projects/editorhelpunsupported")]
        public static bool IsBleedingEdgeBuild()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.IsBleedingEdgeBuild");
                return false;
            }
            return false;
        }

        [Unbound.EditorFaithful("retail Editor profile, tests/projects/editorhelpunsupported")]
        public static bool IsNativeCodeBuiltInReleaseMode()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.IsNativeCodeBuiltInReleaseMode");
                return false;
            }
            return true;
        }

        public static bool IsRegistryValidationDisabled
        {
            get
            {
                if (!Compat.EditorUnsupportedMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Unsupported.IsRegistryValidationDisabled");
                    return false;
                }
                return IsSourceBuild() && s_RegistryValidationDisabled;
            }
            set
            {
                if (!Compat.EditorUnsupportedMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Unsupported.IsRegistryValidationDisabled");
                    return;
                }
                s_RegistryValidationDisabled = value;
            }
        }

        /// <summary>Whether <paramref name="target"/> is currently being destroyed (true during
        /// <c>OnDisable</c> and <c>OnDestroy</c>, false on a live instance; measured on Unity
        /// 6000.0.71f1, tests/projects/editorhelpunsupported unsup.isDestroySO.*).</summary>
        public static bool IsDestroyScriptableObject(ScriptableObject target)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.IsDestroyScriptableObject");
                return false;
            }
            return !ReferenceEquals(target, null) && target.m_IsDestroying;
        }

        /// <summary>Looks up a type by its Unity full name (using <c>/</c> for nested types, not
        /// CLR <c>+</c>; measured on Unity 6000.0.71f1, tests/projects/editorhelpunsupported
        /// unsup.type.*).</summary>
        public static Type GetTypeFromFullName(string fullName)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetTypeFromFullName");
                return null;
            }
            if (string.IsNullOrEmpty(fullName) || fullName.IndexOf('+') >= 0)
                return null;

            string clrName = fullName.IndexOf('/') >= 0 ? fullName.Replace('/', '+') : fullName;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (GameDomain.IsStaleCollectible(asm)) continue;
                var t = asm.GetType(clrName, throwOnError: false);
                if (t != null)
                    return t;
            }
            return null;
        }

        internal static Vector3 MakeNiceVector3(Vector3 vector)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.MakeNiceVector3");
                return default;
            }
            return new Vector3(MakeNiceFloat(vector.x), MakeNiceFloat(vector.y), MakeNiceFloat(vector.z));
        }

        static float MakeNiceFloat(float value)
        {
            if (!float.IsFinite(value)) return value;
            float rounded = MathF.Round(value);
            if (MathF.Abs(value - rounded) < 1e-5f)
                return rounded == 0f ? 0f : rounded;
            return value;
        }

        public static string ResolveSymlinks(string path)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.ResolveSymlinks");
                return null;
            }
            return FileUtil.ResolveSymlinks(path);
        }

        const ushort k_AttrBitMapCount = 5;        // macOS <sys/attr.h> ATTR_BIT_MAP_COUNT
        const uint k_AttrCmnFlags = 0x00040000u;   // macOS <sys/attr.h> ATTR_CMN_FLAGS
        const uint k_UfHidden = 0x00008000u;       // macOS <sys/stat.h> UF_HIDDEN

        [StructLayout(LayoutKind.Sequential)]
        struct MacAttrList
        {
            public ushort BitmapCount;
            public ushort Reserved;
            public uint CommonAttr;
            public uint VolAttr;
            public uint DirAttr;
            public uint FileAttr;
            public uint ForkAttr;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MacFlagsAttrBuf
        {
            public uint Length;
            public uint Flags;
        }

        [DllImport("/usr/lib/libSystem.B.dylib")]
        static extern unsafe int getattrlist(byte* path, MacAttrList* attrList, MacFlagsAttrBuf* attrBuf, nuint attrBufSize, uint options);

        /// <summary>Whether the OS marks <paramref name="path"/> as hidden (measured on macOS
        /// Unity 6000.0.71f1, tests/projects/editorhelpunsupported unsup.hidden.*: true for
        /// <c>chflags hidden</c> (<c>UF_HIDDEN</c>), false for dotfiles, tilde backups, .meta
        /// files, missing paths, empty and null; unmeasured on Linux, which logs
        /// <see cref="Stubs.Ignored"/>).</summary>
        public static bool IsHiddenFile(string path)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.IsHiddenFile");
                return false;
            }
            if (string.IsNullOrEmpty(path)) return false;
            if (!OperatingSystem.IsMacOS())
            {
                Stubs.Ignored("UnityEditor.Unsupported.IsHiddenFile", "OS hidden-file attribute check is only measured on macOS");
                return false;
            }
            int maxBytes = Encoding.UTF8.GetMaxByteCount(path.Length) + 1;
            byte[] heap = maxBytes <= 512 ? null : new byte[maxBytes];
            Span<byte> pathUtf8 = heap != null ? heap : stackalloc byte[maxBytes];
            int len = Encoding.UTF8.GetBytes(path, pathUtf8);
            pathUtf8[len] = 0;
            var attrs = new MacAttrList { BitmapCount = k_AttrBitMapCount, CommonAttr = k_AttrCmnFlags };
            MacFlagsAttrBuf result;
            unsafe
            {
                fixed (byte* pPath = pathUtf8)
                {
                    return getattrlist(pPath, &attrs, &result, (nuint)sizeof(MacFlagsAttrBuf), 0) == 0
                        && (result.Flags & k_UfHidden) != 0;
                }
            }
        }

        [Obsolete("GetLocalIdentifierInFile() is deprecated. Use GetLocalIdentifierInFileForPersistentObject() instead.", false)]
        public static int GetLocalIdentifierInFile(int instanceID)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetLocalIdentifierInFile");
                return 0;
            }
            return AssetDatabase.TryGetGUIDAndLocalFileIdentifier(instanceID, out _, out long id) ? (int)id : 0;
        }

        public static ulong GetLocalIdentifierInFileForPersistentObject(Object obj)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetLocalIdentifierInFileForPersistentObject");
                return 0UL;
            }
            if (obj == null)
                throw new ArgumentNullException(nameof(obj));
            if (!EditorUtility.IsPersistent(obj))
                throw new ArgumentException("Input object must be persistent");
            return AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out _, out long id) ? (ulong)id : 0UL;
        }

        /// <summary>Toggles <see cref="RenderSettings.fog"/> without marking the scene dirty.
        /// Note: an un-restored Edit-mode change still alters the live <c>s_Fog</c> value that
        /// <see cref="RenderSettings.IsModified"/> hashes for clean Play-mode reload.</summary>
        public static void SetRenderSettingsUseFogNoDirty(bool fog)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.SetRenderSettingsUseFogNoDirty");
                return;
            }
            RenderSettings.fog = fog;
        }

        public static void SetQualitySettingsShadowDistanceTemporarily(float distance)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.SetQualitySettingsShadowDistanceTemporarily");
                return;
            }
            QualitySettings.shadowDistance = distance;
        }

        public static Object GetRenderSettings()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetRenderSettings");
                return null;
            }
            return RenderSettings.GetRenderSettings();
        }

        public static bool useScriptableRenderPipeline
        {
            get
            {
                if (!Compat.EditorUnsupportedMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Unsupported.useScriptableRenderPipeline");
                    return false;
                }
                return s_UseScriptableRenderPipeline;
            }
            set
            {
                if (!Compat.EditorUnsupportedMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Unsupported.useScriptableRenderPipeline");
                    return;
                }
                if (!value && UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null)
                {
                    Stubs.Ignored(
                        "UnityEditor.Unsupported.useScriptableRenderPipeline",
                        "Disabling SRP rendering via Unsupported.useScriptableRenderPipeline is not wired to RenderPipelineManager");
                }
                s_UseScriptableRenderPipeline = value;
            }
        }

        public static void SceneTrackerFlushDirty()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.SceneTrackerFlushDirty");
                return;
            }
        }

        internal static void TickHierarchyHasChanged()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.TickHierarchyHasChanged");
                return;
            }
            if (EditorApplication.ConsumeHierarchyDirty())
                EditorApplication.Internal_CallHierarchyHasChanged();
        }

        [Obsolete("SetApplicationSettingCompressAssetsOnImport is deprecated. Use EditorUserSettings.compressAssetsOnImport", false)]
        public static void SetApplicationSettingCompressAssetsOnImport(bool value)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.SetApplicationSettingCompressAssetsOnImport");
                return;
            }
            EditorUserSettings.compressAssetsOnImport = value;
        }

        [Obsolete("GetApplicationSettingCompressAssetsOnImportis deprecated. Use EditorUserSettings.compressAssetsOnImport", false)]
        public static bool GetApplicationSettingCompressAssetsOnImport()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetApplicationSettingCompressAssetsOnImport");
                return false;
            }
            return EditorUserSettings.compressAssetsOnImport;
        }

        public static void ClearSkinCache()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.ClearSkinCache");
                return;
            }
        }

        [Obsolete("CaptureScreenshotImmediate is deprecated. Use UnityEngine.ScreenCapture.CaptureScreenshot instead.", true)]
        public static void CaptureScreenshotImmediate(string filePath, int x, int y, int width, int height)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.CaptureScreenshotImmediate");
                return;
            }
            Debug.LogError("CaptureScreenshotImmediate is deprecated. Use UnityEngine.ScreenCapture.CaptureScreenshot instead.");
        }

        public static string[] GetSubmenus(string menuPath)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetSubmenus");
                return Array.Empty<string>();
            }
            return Menu.ExtractSubmenus(menuPath);
        }

        internal static string[] GetSubmenusLocalized(string menuPath)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetSubmenusLocalized");
                return Array.Empty<string>();
            }
            var items = Menu.GetMenuItems(menuPath, false, true);
            var paths = new string[items.Length];
            for (int i = 0; i < paths.Length; i++) paths[i] = items[i].path;
            return paths;
        }

        public static string[] GetSubmenusIncludingSeparators(string menuPath)
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetSubmenusIncludingSeparators");
                return Array.Empty<string>();
            }
            var items = Menu.GetMenuItems(menuPath, true, false);
            var paths = new string[items.Length];
            for (int i = 0; i < paths.Length; i++) paths[i] = items[i].path;
            return paths;
        }

        internal static float GetFrameTimeCalculatedForEachEditorPlayerLoop()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.GetFrameTimeCalculatedForEachEditorPlayerLoop");
                return 0f;
            }
            float dt = Time.unscaledDeltaTime;
            return float.IsFinite(dt) && dt >= 0f ? dt : 0f;
        }

        internal static bool IsEditorPlayerLoopWaiting()
        {
            if (!Compat.EditorUnsupportedMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unsupported.IsEditorPlayerLoopWaiting");
                return false;
            }
            return false;
        }
    }
}
