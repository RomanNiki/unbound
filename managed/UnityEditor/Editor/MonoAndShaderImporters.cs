using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>Shared named-object reference list reader/writer for <see cref="MonoImporter"/>
    /// (<c>defaultReferences</c>, <c>icon</c>) and <see cref="ShaderImporter"/>
    /// (<c>defaultTextures</c>, <c>nonModifiableTextures</c>); matches Unity 6000.0.71f1,
    /// tests/projects/monoshaderimporters.</summary>
    internal static class ImporterMetaRefs
    {
        internal struct NamedRef
        {
            internal string Name;
            internal Object Live;
            internal ObjectRef Stored;
            internal bool HasLive;
        }

        internal static void ReadList(YNode body, string key, List<NamedRef> target)
        {
            target.Clear();
            var seq = body?.Get(key)?.Seq();
            if (seq == null) return;
            foreach (var entry in seq)
            {
                if (entry == null || entry.Kind != YKind.Map || entry.Keys.Length == 0) continue;
                target.Add(new NamedRef
                {
                    Name = entry.Keys[0] ?? "",
                    Stored = entry.Values[0].AsRef(),
                    HasLive = false,
                });
            }
        }

        internal static void SetList<T>(List<NamedRef> list, string[] names, T[] values) where T : Object
        {
            if (names == null && values == null)
            {
                list.Clear();
                return;
            }
            if (names == null || values == null || names.Length != values.Length)
                throw new ArgumentException("Name and target arrays must have the same length.");
            list.Clear();
            for (int i = 0; i < names.Length; i++)
            {
                list.Add(new NamedRef
                {
                    Name = names[i] ?? "",
                    Live = values[i],
                    HasLive = true,
                });
            }
        }

        internal static Object Resolve(in NamedRef entry, Type expected = null)
        {
            if (entry.HasLive)
                return entry.Live != null && (expected == null || expected.IsInstanceOfType(entry.Live)) ? entry.Live : null;
            return ResolveStored(entry.Stored, expected);
        }

        internal static Object ResolveStored(ObjectRef stored, Type expected = null)
        {
            if (stored.IsNull || string.IsNullOrEmpty(stored.Guid)) return null;
            try
            {
                var obj = AssetDatabaseRuntime.Load(stored.Guid, stored.FileId, expected);
                return obj != null && (expected == null || expected.IsInstanceOfType(obj)) ? obj : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static Object FindFirst(List<NamedRef> list, string name, Type expected, out int instanceId)
        {
            instanceId = 0;
            if (name == null) return null;
            for (int i = 0; i < list.Count; i++)
            {
                if (!string.Equals(list[i].Name, name, StringComparison.Ordinal)) continue;
                var obj = Resolve(list[i], expected);
                instanceId = obj != null ? obj.GetInstanceID() : 0;
                return obj;
            }
            return null;
        }

        static bool IsBuiltinGuid(string guid)
        {
            if (guid == null || !guid.StartsWith("0000000000000000", StringComparison.Ordinal))
                return false;
            try { return UnityYamlWriter.Writer.IsBuiltinGuid(guid); }
            catch (InvalidOperationException) { return guid != "00000000000000001000000000000000"; }
        }

        internal static YText FormatObjectRef(Object live, ObjectRef stored, bool hasLive)
        {
            if (!hasLive)
                return FormatStoredRef(stored);
            if (live == null
                || !live.IsPersistentAsset
                || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(live, out var guid, out var fileId)
                || string.IsNullOrEmpty(guid))
            {
                return ZeroInstanceIdMap();
            }
            int type = IsBuiltinGuid(guid) ? 0 : AssetDatabase.IsNativeAsset(live) ? 2 : 3;
            return ExternalRefMap(fileId, guid, type);
        }

        static YText FormatStoredRef(ObjectRef stored)
        {
            if (stored.IsNull || string.IsNullOrEmpty(stored.Guid))
                return ZeroInstanceIdMap();
            int type = IsBuiltinGuid(stored.Guid) ? 0 : (stored.Type != 0 ? stored.Type : 3);
            return ExternalRefMap(stored.FileId, stored.Guid, type);
        }

        static YText ZeroInstanceIdMap()
        {
            var map = YText.Map(flow: true);
            map.Add("instanceID", YText.Scalar("0"));
            map.Raw = "{instanceID: 0}";
            return map;
        }

        static YText ExternalRefMap(long fileId, string guid, int type)
        {
            string fid = fileId.ToString(CultureInfo.InvariantCulture);
            string tp = type.ToString(CultureInfo.InvariantCulture);
            var map = YText.Map(flow: true);
            map.Add("fileID", YText.Scalar(fid));
            map.Add("guid", YText.Scalar(guid));
            map.Add("type", YText.Scalar(tp));
            map.Raw = $"{{fileID: {fid}, guid: {guid}, type: {tp}}}";
            return map;
        }

        internal static void WriteList(YText section, string key, List<NamedRef> list)
        {
            if (list.Count == 0)
            {
                section.Set(key, YText.Seq(flow: true));
                return;
            }
            var seq = YText.Seq();
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                var entry = YText.Map();
                entry.Add(UnityYamlWriter.Scalar(item.Name ?? ""), FormatObjectRef(item.Live, item.Stored, item.HasLive));
                seq.Items.Add(entry);
            }
            section.Set(key, seq);
        }
    }

    public partial class MonoImporter
    {
        readonly List<ImporterMetaRefs.NamedRef> m_DefaultReferences = new List<ImporterMetaRefs.NamedRef>();
        int m_ExecutionOrder;
        Texture2D m_IconLive;
        ObjectRef m_IconStored;
        bool m_HasIconLive;

        internal override bool UsesDirtyFlagForWrite => Compat.MonoShaderImportersMeasured;

        internal override void ReadSettings(YNode body)
        {
            m_ExecutionOrder = unchecked((short)(body?.Int("executionOrder") ?? 0));
            m_IconStored = body?.Ref("icon") ?? default;
            m_IconLive = null;
            m_HasIconLive = false;
            ImporterMetaRefs.ReadList(body, "defaultReferences", m_DefaultReferences);
            if (m_Loaded && Compat.MonoShaderImportersMeasured && !string.IsNullOrEmpty(m_Guid))
                GameDomain.SetExecutionOrder(m_Guid, m_ExecutionOrder);
        }

        internal override bool WriteCustomMeta(YText section)
        {
            ImporterMetaRefs.WriteList(section, "defaultReferences", m_DefaultReferences);
            section.Set("executionOrder", YText.Scalar(m_ExecutionOrder.ToString(CultureInfo.InvariantCulture)));
            section.Set("icon", ImporterMetaRefs.FormatObjectRef(m_IconLive, m_IconStored, m_HasIconLive));
            return true;
        }

        internal override void Reimported()
        {
            if (Compat.MonoShaderImportersMeasured && Native.IsReady)
                ReloadSettings();
        }

        internal static bool IsSingleScriptAsset(MonoScript script) =>
            !script.m_FromPlugin && script.m_FileId == MonoScript.ScriptFileId;

        internal static void ResolveScriptLocation(MonoScript script, out string guid, out string path)
        {
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(script, out guid, out _) && !string.IsNullOrEmpty(guid))
            {
                try { path = AssetDatabase.GetAssetPath(script); }
                catch (InvalidOperationException) { path = ""; }
                return;
            }
            guid = script.m_Guid ?? "";
            if (string.IsNullOrEmpty(guid))
            {
                path = "";
                return;
            }
            try { path = AssetDatabase.GUIDToAssetPath(guid); }
            catch (InvalidOperationException) { path = ""; }
        }

        /// <summary>Sets a script's execution order (stored as signed 16-bit integer), saves the
        /// <see cref="MonoImporter"/> settings into its <c>.meta</c>, and reimports the script
        /// (matches Unity 6000.0.71f1, tests/projects/monoshaderimporters mono.order.*).</summary>
        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public static void SetExecutionOrder(MonoScript script, int order)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MonoImporter.SetExecutionOrder");
                return;
            }
            if (script == null) throw new ArgumentNullException(nameof(script));
            int stored = unchecked((short)order);
            var type = script.GetClass();
            if (type != null) ScriptMessages.SetExecutionOrder(type, stored);
            if (!IsSingleScriptAsset(script))
            {
                Stubs.Ignored("UnityEditor.MonoImporter.SetExecutionOrder(plugin)",
                    "for a non-.cs MonoScript (such as a plugin DLL script) is only kept in memory until domain reload and not persisted to its .meta (unmeasured)");
                return;
            }
            ResolveScriptLocation(script, out var guid, out var path);
            if (!string.IsNullOrEmpty(guid))
                GameDomain.SetExecutionOrder(guid, stored);
            if (string.IsNullOrEmpty(path)) return;
            if (!AssetDatabase.Editable(path))
            {
                Stubs.Ignored("UnityEditor.MonoImporter.SetExecutionOrder(read-only)",
                    "for a read-only package script is only kept in memory and not persisted to its .meta (unmeasured)");
                return;
            }
            var meta = AssetDatabase.FileOf(path) + ".meta";
            if (!File.Exists(meta)) return;
            try
            {
                var root = UnityYamlText.ParseTopLevel(File.ReadAllText(meta));
                var section = root.Get("MonoImporter");
                if (section == null || section.Kind != YKind.Map)
                {
                    Debug.LogWarning($"Unbound: {path}.meta has no MonoImporter section; executionOrder was not written to disk.");
                    return;
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogError($"Unbound: reading the .meta of {path}: {e.Message}");
                return;
            }
            if (AssetImporter.GetAtPath(path) is MonoImporter importer)
            {
                importer.m_ExecutionOrder = stored;
                importer.m_SettingsChanged = true;
                EditorUtility.SetDirty(importer);
                if (Native.IsReady)
                    importer.SaveAndReimport();
                else
                    ImporterMeta.Write(importer);
            }
        }

        /// <summary>Sets the script's default object references, persisted on
        /// <see cref="AssetImporter.SaveAndReimport"/> (matches Unity 6000.0.71f1,
        /// tests/projects/monoshaderimporters mono.refs.*).</summary>
        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public void SetDefaultReferences(string[] name, Object[] target)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MonoImporter.SetDefaultReferences");
                return;
            }
            CheckImporterState("SetDefaultReferences");
            ImporterMetaRefs.SetList(m_DefaultReferences, name, target);
            m_SettingsChanged = true;
            EditorUtility.SetDirty(this);
        }

        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public Object GetDefaultReference(string name)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MonoImporter.GetDefaultReference");
                return null;
            }
            return GetDefaultReference(name, out _);
        }

        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        internal Object GetDefaultReference(string name, out int instanceId)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                instanceId = 0;
                Stubs.NotImplemented("UnityEditor.MonoImporter.GetDefaultReference");
                return null;
            }
            CheckImporterState("GetDefaultReference");
            return ImporterMetaRefs.FindFirst(m_DefaultReferences, name, null, out instanceId);
        }

        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        internal static void GetDefaultReferencesInternal(MonoScript script, List<string> names, List<Object> targets)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MonoImporter.GetDefaultReferencesInternal");
                return;
            }
            if (script == null) throw new ArgumentNullException(nameof(script));
            if (names == null || targets == null) throw new NullReferenceException("List must be non-null.");
            names.Clear();
            targets.Clear();
            ResolveScriptLocation(script, out _, out var path);
            if (string.IsNullOrEmpty(path) || !(AssetImporter.GetAtPath(path) is MonoImporter importer)) return;
            for (int i = 0; i < importer.m_DefaultReferences.Count; i++)
            {
                var entry = importer.m_DefaultReferences[i];
                names.Add(entry.Name);
                targets.Add(ImporterMetaRefs.Resolve(entry));
            }
        }

        /// <summary>Sets the custom icon texture for this script, persisted on
        /// <see cref="AssetImporter.SaveAndReimport"/> (matches Unity 6000.0.71f1,
        /// tests/projects/monoshaderimporters mono.icon.*).</summary>
        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public void SetIcon(Texture2D icon)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MonoImporter.SetIcon");
                return;
            }
            CheckImporterState("SetIcon");
            m_IconLive = icon;
            m_HasIconLive = true;
            m_SettingsChanged = true;
            EditorUtility.SetDirty(this);
        }

        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public Texture2D GetIcon()
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MonoImporter.GetIcon");
                return null;
            }
            CheckImporterState("GetIcon");
            if (m_HasIconLive) return m_IconLive != null ? m_IconLive : null;
            return ImporterMetaRefs.ResolveStored(m_IconStored, typeof(Texture2D)) as Texture2D;
        }
    }

    public sealed partial class ShaderImporter
    {
        readonly List<ImporterMetaRefs.NamedRef> m_DefaultTextures = new List<ImporterMetaRefs.NamedRef>();
        readonly List<ImporterMetaRefs.NamedRef> m_NonModifiableTextures = new List<ImporterMetaRefs.NamedRef>();

        internal override bool UsesDirtyFlagForWrite => Compat.MonoShaderImportersMeasured;

        internal override void ReadSettings(YNode body)
        {
            ImporterMetaRefs.ReadList(body, "defaultTextures", m_DefaultTextures);
            ImporterMetaRefs.ReadList(body, "nonModifiableTextures", m_NonModifiableTextures);
        }

        internal override bool WriteCustomMeta(YText section)
        {
            ImporterMetaRefs.WriteList(section, "defaultTextures", m_DefaultTextures);
            ImporterMetaRefs.WriteList(section, "nonModifiableTextures", m_NonModifiableTextures);
            return true;
        }

        internal override void Reimported()
        {
            if (Compat.MonoShaderImportersMeasured && Native.IsReady)
                ReloadSettings();
        }

        /// <summary>The <see cref="Shader"/> asset imported by this importer (matches Unity
        /// 6000.0.71f1, tests/projects/monoshaderimporters shader.*.getShader).</summary>
        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public Shader GetShader()
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderImporter.GetShader");
                return null;
            }
            CheckImporterState("GetShader");
            return string.IsNullOrEmpty(assetPath) ? null : AssetDatabase.LoadAssetAtPath<Shader>(assetPath);
        }

        /// <summary>Sets default textures for shader properties, persisted on
        /// <see cref="AssetImporter.SaveAndReimport"/> (matches Unity 6000.0.71f1,
        /// tests/projects/monoshaderimporters shader.blank.*).</summary>
        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public void SetDefaultTextures(string[] name, Texture[] textures)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderImporter.SetDefaultTextures");
                return;
            }
            CheckImporterState("SetDefaultTextures");
            ImporterMetaRefs.SetList(m_DefaultTextures, name, textures);
            m_SettingsChanged = true;
            EditorUtility.SetDirty(this);
        }

        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public Texture GetDefaultTexture(string name)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderImporter.GetDefaultTexture");
                return null;
            }
            CheckImporterState("GetDefaultTexture");
            return ImporterMetaRefs.FindFirst(m_DefaultTextures, name, typeof(Texture), out _) as Texture;
        }

        /// <summary>Sets non-modifiable textures for shader properties, persisted on
        /// <see cref="AssetImporter.SaveAndReimport"/> (matches Unity 6000.0.71f1,
        /// tests/projects/monoshaderimporters shader.blank.*).</summary>
        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public void SetNonModifiableTextures(string[] name, Texture[] textures)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderImporter.SetNonModifiableTextures");
                return;
            }
            CheckImporterState("SetNonModifiableTextures");
            ImporterMetaRefs.SetList(m_NonModifiableTextures, name, textures);
            m_SettingsChanged = true;
            EditorUtility.SetDirty(this);
        }

        [Unbound.ImplementedIn(Compat.MonoShaderImportersFamily)]
        public Texture GetNonModifiableTexture(string name)
        {
            if (!Compat.MonoShaderImportersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderImporter.GetNonModifiableTexture");
                return null;
            }
            CheckImporterState("GetNonModifiableTexture");
            return ImporterMetaRefs.FindFirst(m_NonModifiableTextures, name, typeof(Texture), out _) as Texture;
        }
    }
}
