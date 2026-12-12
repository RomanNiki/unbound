using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// The project's per-user config values. Values the Editor saved (`UserSettings/EditorUserSettings.asset`)
    /// are read; what the game sets goes to Unbound's own copy (`Library/Unbound/EditorUserSettings.asset`,
    /// the same format), so the user's file is never written.
    /// </summary>
    public sealed partial class EditorUserSettings : UnityEngine.Object
    {
        static Dictionary<string, string> s_Values;
        static Dictionary<string, string> s_Own;
        static readonly HashSet<string> s_PrivateKeys = new HashSet<string>(StringComparer.Ordinal);
        static string s_ScalarsUnityFile;
        static readonly Dictionary<string, int> s_Scalars = new Dictionary<string, int>(StringComparer.Ordinal);
        static bool s_WorkOffline;

        static string UnityFile => Path.Combine(ProjectInfo.ProjectPath ?? "", "UserSettings", "EditorUserSettings.asset");
        static string OwnFile => ProjectInfo.UnboundPath("EditorUserSettings.asset");

        static Dictionary<string, string> Values
        {
            get
            {
                if (s_Values != null) return s_Values;
                s_Values = new Dictionary<string, string>();
                s_Own = new Dictionary<string, string>();
                s_PrivateKeys.Clear();
                try
                {
                    foreach (var pair in ConfigValues.ReadWithFlags(UnityFile))
                    {
                        s_Values[pair.Key] = pair.Value.Value;
                        if ((pair.Value.Flags & 1) != 0) s_PrivateKeys.Add(pair.Key);
                        else s_PrivateKeys.Remove(pair.Key);
                    }
                    foreach (var pair in ConfigValues.ReadWithFlags(OwnFile))
                    {
                        s_Values[pair.Key] = s_Own[pair.Key] = pair.Value.Value;
                        if ((pair.Value.Flags & 1) != 0) s_PrivateKeys.Add(pair.Key);
                        else s_PrivateKeys.Remove(pair.Key);
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: could not read EditorUserSettings: {e.Message}");
                }
                return s_Values;
            }
        }

        static Dictionary<string, int> Scalars
        {
            get
            {
                var path = UnityFile;
                if (s_ScalarsUnityFile == path) return s_Scalars;
                s_ScalarsUnityFile = path;
                s_Scalars.Clear();
                try
                {
                    if (File.Exists(path))
                    {
                        foreach (var doc in UnityYamlText.Parse(File.ReadAllText(path)))
                        {
                            if (doc.Body == null) continue;
                            for (int i = 0; i < doc.Body.Keys.Count; i++)
                            {
                                var val = doc.Body.Values[i];
                                if (val.Kind == YKind.Scalar
                                    && int.TryParse(val.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v))
                                    s_Scalars[doc.Body.Keys[i]] = v;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: could not read EditorUserSettings properties: {e.Message}");
                }
                return s_Scalars;
            }
        }

        static bool CheckUserSettingsMeasured(string member)
        {
            if (Compat.EditorUserBuildSettingsMeasured) return true;
            Stubs.NotImplemented(member);
            return false;
        }

        static bool GetBoolSetting(string member, string yamlKey, bool defaultValue)
        {
            if (!CheckUserSettingsMeasured(member)) return false;
            return Scalars.TryGetValue(yamlKey, out int v) ? v != 0 : defaultValue;
        }

        static void SetBoolSetting(string member, string yamlKey, bool value)
        {
            if (!CheckUserSettingsMeasured(member)) return;
            Scalars[yamlKey] = value ? 1 : 0;
        }

        /// <summary>The value set for a name; null when none is. Private config values set via
        /// <see cref="SetPrivateConfigValue"/> return <c>"********"</c> (measured on Unity 6000.0.71f1,
        /// tests/projects/editoruserbuildsettings eus.private.*).</summary>
        public static string GetConfigValue(string name)
        {
            if (name == null) return null;
            if (!Values.TryGetValue(name, out var v)) return null;
            return s_PrivateKeys.Contains(name) && v.Length > 0 ? "********" : v;
        }

        // The native side takes the string as a core::string: null is stored as "".
        public static void SetConfigValue(string name, string value)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            value ??= "";
            var values = Values;
            bool wasPrivate = s_PrivateKeys.Remove(name);
            if (!wasPrivate && values.TryGetValue(name, out var old) && old == value) return;
            s_Values[name] = value;
            s_Own[name] = value;
            try
            {
                ConfigValues.Write(OwnFile, s_Own, s_PrivateKeys);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: could not save EditorUserSettings: {e.Message}");
            }
        }

        internal static void SetPrivateConfigValue(string name, string value)
        {
            if (!CheckUserSettingsMeasured("UnityEditor.EditorUserSettings.SetPrivateConfigValue")) return;
            if (name == null) throw new ArgumentNullException(nameof(name));
            value ??= "";
            _ = Values;
            s_PrivateKeys.Add(name);
            s_Values[name] = value;
            s_Own[name] = value;
            try
            {
                ConfigValues.Write(OwnFile, s_Own, s_PrivateKeys);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: could not save EditorUserSettings: {e.Message}");
            }
        }

        /// <summary>Resets in-memory config values and user settings to Unity 6000.0.71f1's built-in
        /// defaults without rewriting the on-disk asset (measured on Unity 6000.0.71f1,
        /// tests/projects/editoruserbuildsettings eus.softReset.*).</summary>
        internal static void SoftReset()
        {
            if (!CheckUserSettingsMeasured("UnityEditor.EditorUserSettings.SoftReset")) return;
            s_Values = new Dictionary<string, string>();
            s_Own = new Dictionary<string, string>();
            s_PrivateKeys.Clear();
            s_ScalarsUnityFile = UnityFile;
            s_Scalars.Clear();
            ResetImportWorkerSettingsToDefaults();
        }

        internal static void ResetCacheForTests()
        {
            s_Values = null;
            s_Own = null;
            s_PrivateKeys.Clear();
            s_ScalarsUnityFile = null;
            s_Scalars.Clear();
            s_WorkOffline = false;
            ClearImportWorkerSettingsCache();
        }

        public static bool AutomaticAdd
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.AutomaticAdd", "m_VCAutomaticAdd", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.AutomaticAdd", "m_VCAutomaticAdd", value);
        }

        public static bool WorkOffline
        {
            get => CheckUserSettingsMeasured("UnityEditor.EditorUserSettings.WorkOffline") && s_WorkOffline;
            set { if (CheckUserSettingsMeasured("UnityEditor.EditorUserSettings.WorkOffline")) s_WorkOffline = value; }
        }

        public static bool showFailedCheckout
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.showFailedCheckout", "m_VCShowFailedCheckout", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.showFailedCheckout", "m_VCShowFailedCheckout", value);
        }

        public static bool overwriteFailedCheckoutAssets
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.overwriteFailedCheckoutAssets", "m_VCOverwriteFailedCheckoutAssets", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.overwriteFailedCheckoutAssets", "m_VCOverwriteFailedCheckoutAssets", value);
        }

        public static bool overlayIcons
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.overlayIcons", "m_VCProjectOverlayIcons", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.overlayIcons", "m_VCProjectOverlayIcons", value);
        }

        public static bool hierarchyOverlayIcons
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.hierarchyOverlayIcons", "m_VCHierarchyOverlayIcons", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.hierarchyOverlayIcons", "m_VCHierarchyOverlayIcons", value);
        }

        public static bool otherOverlayIcons
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.otherOverlayIcons", "m_VCOtherOverlayIcons", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.otherOverlayIcons", "m_VCOtherOverlayIcons", value);
        }

        public static bool allowAsyncStatusUpdate
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.allowAsyncStatusUpdate", "m_VCAllowAsyncUpdate", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.allowAsyncStatusUpdate", "m_VCAllowAsyncUpdate", value);
        }

        public static bool scanLocalPackagesOnConnect
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.scanLocalPackagesOnConnect", "m_VCScanLocalPackagesOnConnect", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.scanLocalPackagesOnConnect", "m_VCScanLocalPackagesOnConnect", value);
        }

        internal static bool DebugCmd
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.DebugCmd", "m_VCDebugCmd", false);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.DebugCmd", "m_VCDebugCmd", value);
        }

        internal static bool DebugOut
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.DebugOut", "m_VCDebugOut", false);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.DebugOut", "m_VCDebugOut", value);
        }

        internal static bool DebugCom
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.DebugCom", "m_VCDebugCom", false);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.DebugCom", "m_VCDebugCom", value);
        }

        public static bool artifactGarbageCollection
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.artifactGarbageCollection", "m_ArtifactGarbageCollection", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.artifactGarbageCollection", "m_ArtifactGarbageCollection", value);
        }

        public static bool compressAssetsOnImport
        {
            get => GetBoolSetting("UnityEditor.EditorUserSettings.compressAssetsOnImport", "m_CompressAssetsOnImport", true);
            set => SetBoolSetting("UnityEditor.EditorUserSettings.compressAssetsOnImport", "m_CompressAssetsOnImport", value);
        }

        public static SemanticMergeMode semanticMergeMode
        {
            get
            {
                if (!CheckUserSettingsMeasured("UnityEditor.EditorUserSettings.semanticMergeMode")) return default;
                return Scalars.TryGetValue("m_SemanticMergeMode", out int v) ? (SemanticMergeMode)v : SemanticMergeMode.Ask;
            }
            set
            {
                if (!CheckUserSettingsMeasured("UnityEditor.EditorUserSettings.semanticMergeMode")) return;
                Scalars["m_SemanticMergeMode"] = (int)value;
            }
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>
    /// `EditorUserSettings.asset`'s `m_ConfigSettings`: each value's UTF-8 bytes XORed with a key
    /// stream and written as lowercase hex. Byte i's key is `(Key[i % 72] + i) & 0xff` (measured on
    /// the 6000.0 Editor: a 300-character value, a UTF-8 one and the values it writes itself).
    /// </summary>
    internal static class ConfigValues
    {
        const string Key = "c02ca0c4eeb7d61afff7830950c8fc69bf4fc59519e18130b978b64495c35b241d6b6c95";

        static byte KeyAt(int i) => (byte)(Key[i % Key.Length] + i);

        internal static string Encode(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(((byte)(bytes[i] ^ KeyAt(i))).ToString("x2"));
            return sb.ToString();
        }

        /// <summary>The value, or null when the text is not hex.</summary>
        internal static string Decode(string hex)
        {
            if (hex.Length % 2 != 0) return null;
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                if (!byte.TryParse(hex.AsSpan(i * 2, 2), System.Globalization.NumberStyles.HexNumber, null, out var b)) return null;
                bytes[i] = (byte)(b ^ KeyAt(i));
            }
            return Encoding.UTF8.GetString(bytes);
        }

        internal static Dictionary<string, string> Read(string path)
        {
            var values = new Dictionary<string, string>();
            foreach (var pair in ReadWithFlags(path)) values[pair.Key] = pair.Value.Value;
            return values;
        }

        internal static Dictionary<string, (string Value, int Flags)> ReadWithFlags(string path)
        {
            var values = new Dictionary<string, (string, int)>();
            if (!File.Exists(path)) return values;
            foreach (var doc in UnityYamlText.Parse(File.ReadAllText(path)))
            {
                var settings = doc.Body?.Get("m_ConfigSettings");
                if (settings == null) continue;
                for (int i = 0; i < settings.Keys.Count; i++)
                {
                    var value = settings.Values[i].Get("value");
                    var text = value == null ? null : Decode(value.Text);
                    if (text == null) continue;
                    var flagsNode = settings.Values[i].Get("flags");
                    int flags = flagsNode != null && int.TryParse(flagsNode.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
                    values[settings.Keys[i]] = (text, flags);
                }
            }
            return values;
        }

        internal static void Write(string path, Dictionary<string, string> values, HashSet<string> privateKeys = null)
        {
            var settings = YText.Map();
            var names = new List<string>(values.Keys);
            names.Sort(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var entry = YText.Map();
                entry.Add("value", YText.Scalar(Encode(values[name])));
                entry.Add("flags", YText.Scalar(privateKeys != null && privateKeys.Contains(name) ? "1" : "0"));
                settings.Add(name, entry);
            }
            var body = YText.Map();
            body.Add("m_ObjectHideFlags", YText.Scalar("0"));
            body.Add("serializedVersion", YText.Scalar("4"));
            body.Add("m_ConfigSettings", settings);
            var doc = new YTextDocument { Header = "--- !u!162 &1", ClassId = 162, FileId = 1, ClassName = "EditorUserSettings", Body = body };
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, UnityYamlText.Write(new List<YTextDocument> { doc }));
        }
    }
}
