using System;
using System.Collections.Generic;
using System.Globalization;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>An asset's importer, as the Editor exposes it: its path and settings.</summary>
    [global::UnityEngine.Scripting.@PreserveAttribute] public partial class AssetImporter : Object
    {
        internal string m_AssetPath = "";

        public AssetImporter()
        {
            if (Compat.UncreatedObjectWrappersMeasured && !ObjectConstruction.TakeBacking(this)) MarkUncreated();
        }

        static string NormalizeString(string value) => value ?? (Compat.UncreatedObjectWrappersMeasured ? "" : null);

        internal void CheckImporterState(string binding)
        {
            if (!Compat.UncreatedObjectWrappersMeasured) return;
            ThrowIfUncreated();
            MainThreadCheck.Check(binding);
        }

        public string assetPath { get { CheckImporterState("get_assetPath"); return NormalizeString(m_AssetPath); } }

        internal bool m_ImportSettingsMissing;

        [Unbound.EditorFaithful("true while OnPreprocessAsset runs for a newly created .meta, false afterwards")]
        public bool importSettingsMissing { get { CheckImporterState("get_importSettingsMissing"); return m_ImportSettingsMissing; } }

        internal bool m_UserDataChanged;
        internal string m_MetaSectionName;
        string m_UserData = "", m_AssetBundleName = "", m_AssetBundleVariant = "";
        public string userData
        {
            get { CheckImporterState("get_userData"); return NormalizeString(m_UserData); }
            set
            {
                CheckImporterState("set_userData");
                var normalized = NormalizeString(value);
                // Changed user data leaves the importer dirty (matches the Unity 6000.0.71f1
                // Editor, tests/projects/importereditor importer.userData) and marks it for
                // preprocessor .meta persistence (tests/projects/assetpostprocessors2).
                if (m_Loaded && normalized != m_UserData)
                {
                    if (UserDataMarksDirty) EditorUtility.SetDirty(this);
                    if (Compat.AssetPostprocessorParityMeasured) m_UserDataChanged = true;
                    PromoteCached();
                }
                m_UserData = normalized;
            }
        }

        /// <summary>Set once the importer has the settings of its .meta: what is set before is
        /// the loading itself, not a change.</summary>
        internal bool m_Loaded;

        /// <summary>Whether changed user data leaves the importer dirty: so for the importers it
        /// is measured for, whose .meta is written by the dirty mark; the others' is unmeasured.</summary>
        internal virtual bool UserDataMarksDirty => false;

        public string assetBundleName
        {
            get { CheckImporterState("get_assetBundleName"); return NormalizeString(m_AssetBundleName); }
            set
            {
                CheckImporterState("set_assetBundleName");
                // In lower case, as the Editor holds AssetBundle names (tests/projects/assetqueries set.name).
                var name = BundleName(NormalizeString(value));
                if (name == m_AssetBundleName) return;
                m_AssetBundleName = name;
                m_BundleFieldsChanged = false;
                BundleChanged(write: true);
            }
        }

        /// <summary>An AssetBundle name in lower case (ASCII letters: the measured names are ASCII;
        /// the asset listing lowers them alike).</summary>
        internal static string BundleName(string value)
        {
            if (value == null) return null;
            var chars = value.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (chars[i] is >= 'A' and <= 'Z') chars[i] = (char)(chars[i] + ('a' - 'A'));
            return new string(chars);
        }

        /// <summary>A new AssetBundle name or variant is saved into the .meta at once, with the
        /// importer's other changes (tests/projects/projectwrites 08.importer.bundle), and the
        /// database has the name with the variant the importer has then (tests/projects/assetqueries
        /// set.*, set_variant.*: a name set before a variant adds both combinations).</summary>
        void BundleChanged(bool write)
        {
            if (string.IsNullOrEmpty(m_AssetPath)) return;
            bool written = write && Unbound.Runtime.ImporterMeta.Write(this);
            if (!written || HasPendingInMemoryEdits) PromoteCached();
            AssetDatabase.BundleNameSet(m_AssetPath, m_AssetBundleName, m_AssetBundleVariant, written);
        }

        internal bool m_BundleFieldsChanged;

        /// <summary>Both at once: one .meta write and one name, the name with its variant
        /// (tests/projects/assetqueries set_both.*).</summary>
        internal void SetBundle(string name, string variant)
        {
            name = BundleName(NormalizeString(name));
            variant = BundleName(NormalizeString(variant));
            if (name == m_AssetBundleName && variant == m_AssetBundleVariant) return;
            m_AssetBundleName = name;
            m_AssetBundleVariant = variant;
            m_BundleFieldsChanged = false;
            BundleChanged(write: true);
        }

        /// <summary>Applies AssetBundle fields in memory (e.g. Preset.ApplyTo or SerializedObject)
        /// without rewriting the .meta or mutating AssetDatabase until persisted.</summary>
        internal void SetBundleFields(string name, string variant)
        {
            name = BundleName(NormalizeString(name));
            variant = BundleName(NormalizeString(variant));
            if (name == m_AssetBundleName && variant == m_AssetBundleVariant) return;
            m_AssetBundleName = name;
            m_AssetBundleVariant = variant;
            m_BundleFieldsChanged = true;
            Changed();
        }

        /// <summary>The AssetBundle name and variant a .meta's section gives, in lower case as the
        /// Editor holds them (tests/projects/assetqueries bundles.all), without writing it.</summary>
        internal void ReadBundle(YNode body)
        {
            m_AssetBundleName = BundleName(body?.Str("assetBundleName") ?? "");
            m_AssetBundleVariant = BundleName(body?.Str("assetBundleVariant") ?? "");
            m_LoadedAssetBundleName = m_AssetBundleName ?? "";
            m_LoadedAssetBundleVariant = m_AssetBundleVariant ?? "";
            m_BundleFieldsChanged = false;
        }

        public string assetBundleVariant
        {
            get { CheckImporterState("get_assetBundleVariant"); return NormalizeString(m_AssetBundleVariant); }
            set
            {
                CheckImporterState("set_assetBundleVariant");
                var variant = BundleName(NormalizeString(value));
                if (variant == m_AssetBundleVariant) return;
                m_AssetBundleVariant = variant;
                m_BundleFieldsChanged = false;
                // Saved at once too, the name with this variant a name of the database
                // (tests/projects/assetqueries set_variant.*).
                BundleChanged(write: true);
            }
        }

        /// <summary>The .meta's <c>externalObjects</c>: imported objects by class and name, remapped
        /// to project assets. Entries read from the .meta keep their reference in
        /// <see cref="m_UnloadedRemaps"/> until the map is first asked for, so that finding an
        /// importer does not load every asset its remaps name.</summary>
        readonly Dictionary<SourceAssetIdentifier, Object> m_ExternalObjects = new Dictionary<SourceAssetIdentifier, Object>();
        readonly Dictionary<SourceAssetIdentifier, (string Guid, long FileId)> m_UnloadedRemaps = new Dictionary<SourceAssetIdentifier, (string, long)>();
        readonly List<YNode> m_PreservedExternalObjects = new List<YNode>();

        internal IEnumerable<string> ExternalObjectGuids()
        {
            foreach (var pair in m_UnloadedRemaps)
                if (!string.IsNullOrEmpty(pair.Value.Guid)) yield return pair.Value.Guid;
            foreach (var pair in m_ExternalObjects)
                if (pair.Value != null && AssetDatabaseRuntime.TryGetLocation(pair.Value, out var guid, out _) && !string.IsNullOrEmpty(guid))
                    yield return guid;
        }

        public Dictionary<SourceAssetIdentifier, Object> GetExternalObjectMap()
        {
            if (m_UnloadedRemaps.Count > 0)
            {
                foreach (var pair in m_UnloadedRemaps)
                    m_ExternalObjects[pair.Key] = AssetDatabaseRuntime.Load(pair.Value.Guid, pair.Value.FileId, pair.Key.type);
                m_UnloadedRemaps.Clear();
            }
            return new Dictionary<SourceAssetIdentifier, Object>(m_ExternalObjects);
        }

        public void AddRemap(SourceAssetIdentifier identifier, Object externalObject)
        {
            m_UnloadedRemaps.Remove(identifier);
            m_ExternalObjects[identifier] = externalObject;
            SyncExternalObjectsToSettings();
            Changed();
            EditorUtility.SetDirty(this);
        }

        public bool RemoveRemap(SourceAssetIdentifier identifier)
        {
            bool removed = m_UnloadedRemaps.Remove(identifier) | m_ExternalObjects.Remove(identifier);
            if (removed)
            {
                SyncExternalObjectsToSettings();
                Changed();
                EditorUtility.SetDirty(this);
            }
            return removed;
        }

        void SyncExternalObjectsToSettings()
        {
            if (m_Settings == null) return;
            var entries = new List<(string TypeStr, string AssemblyStr, string Name, YNode Item)>();
            foreach (var pair in m_UnloadedRemaps)
            {
                if (pair.Key.type == null) continue;
                string typeStr = ExternalTypeString(pair.Key.type);
                string assemblyStr = pair.Key.type.Assembly.GetName().Name ?? "";
                string name = pair.Key.name ?? "";
                entries.Add((typeStr, assemblyStr, name, ExternalEntryNode(typeStr, assemblyStr, name, ExternalRefNode(pair.Value.Guid, pair.Value.FileId))));
            }
            foreach (var pair in m_ExternalObjects)
            {
                if (pair.Key.type == null) continue;
                string typeStr = ExternalTypeString(pair.Key.type);
                string assemblyStr = pair.Key.type.Assembly.GetName().Name ?? "";
                string name = pair.Key.name ?? "";
                YNode second = pair.Value != null && AssetDatabaseRuntime.TryGetLocation(pair.Value, out var guid, out var fileId)
                    ? ExternalRefNode(guid, fileId)
                    : ExternalNullRefNode();
                entries.Add((typeStr, assemblyStr, name, ExternalEntryNode(typeStr, assemblyStr, name, second)));
            }
            foreach (var preserved in m_PreservedExternalObjects)
            {
                var first = preserved.Get("first");
                entries.Add((first?.Get("type")?.AsString() ?? "", first?.Get("assembly")?.AsString() ?? "", first?.Get("name")?.AsString() ?? "", preserved));
            }
            if (entries.Count == 0)
            {
                MetaSettings.SetDirectNode(m_Settings, "externalObjects", new YNode
                {
                    Kind = YKind.Map,
                    Keys = Array.Empty<string>(),
                    Values = Array.Empty<YNode>(),
                });
                return;
            }
            // Unity 6000.0.71f1 orders externalObjects by (type, assembly, name)
            // (tests/projects/packageextractcompress extract/multiRemapOrder).
            entries.Sort((a, b) =>
            {
                int c = string.Compare(a.TypeStr, b.TypeStr, StringComparison.Ordinal);
                if (c != 0) return c;
                c = string.Compare(a.AssemblyStr, b.AssemblyStr, StringComparison.Ordinal);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
            });
            var items = new YNode[entries.Count];
            for (int i = 0; i < entries.Count; i++)
                items[i] = entries[i].Item;
            MetaSettings.SetDirectNode(m_Settings, "externalObjects", new YNode { Kind = YKind.Seq, Items = items });
        }

        static YNode ExternalEntryNode(string typeStr, string assemblyStr, string name, YNode second)
        {
            var first = new YNode
            {
                Kind = YKind.Map,
                Keys = new[] { "type", "assembly", "name" },
                Values = new[] { ScalarNode(typeStr), ScalarNode(assemblyStr), ScalarNode(name) },
            };
            return new YNode
            {
                Kind = YKind.Map,
                Keys = new[] { "first", "second" },
                Values = new[] { first, second },
            };
        }

        static string ExternalTypeString(Type type) =>
            string.IsNullOrEmpty(type.Namespace) ? type.Name : type.Namespace + ":" + type.Name;

        static YNode ScalarNode(string s) => new YNode { Kind = YKind.Scalar, Scalar = s ?? "" };

        static YNode ExternalNullRefNode() => new YNode
        {
            Kind = YKind.Map,
            Keys = new[] { "fileID" },
            Values = new[] { ScalarNode("0") },
        };

        static YNode ExternalRefNode(string guid, long fileId)
        {
            if (string.IsNullOrEmpty(guid) || fileId == 0) return ExternalNullRefNode();
            string path = AssetDatabaseRuntime.PathOf(guid) ?? (Native.IsReady ? AssetDatabase.GUIDToAssetPath(guid) : null);
            string kind = !string.IsNullOrEmpty(path) && Native.IsReady ? AssetDatabase.Kind(path) : null;
            string refType = kind is "yaml" or "prefab" or "scene" or null ? "2" : "3";
            return new YNode
            {
                Kind = YKind.Map,
                Keys = new[] { "fileID", "guid", "type" },
                Values = new[]
                {
                    ScalarNode(fileId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ScalarNode(guid),
                    ScalarNode(refType),
                },
            };
        }

        /// <summary>Reads the .meta's <c>externalObjects</c> entries (<c>first: {type: "Namespace:Class",
        /// assembly, name}</c>, <c>second: {fileID, guid}</c>); an entry naming a class Unbound does not
        /// know is skipped. Every importer's .meta lists its remaps this way.</summary>
        internal void ReadExternalObjects(YNode settings)
        {
            m_ExternalObjects.Clear();
            m_UnloadedRemaps.Clear();
            m_PreservedExternalObjects.Clear();
            var entries = settings?.Get("externalObjects");
            if (entries == null || entries.Kind != YKind.Seq) return;
            foreach (var entry in entries.Items)
            {
                var first = entry.Get("first");
                var type = ExternalType(first?.Get("type")?.AsString());
                var name = first?.Get("name")?.AsString();
                if (type == null || string.IsNullOrEmpty(name))
                {
                    m_PreservedExternalObjects.Add(entry);
                    continue;
                }
                var id = new SourceAssetIdentifier(type, name);
                var target = entry.Ref("second");
                if (target.IsNull)
                {
                    m_UnloadedRemaps.Remove(id);
                    m_ExternalObjects[id] = null;
                }
                else
                {
                    m_ExternalObjects.Remove(id);
                    m_UnloadedRemaps[id] = (target.Guid, target.FileId);
                }
            }
        }

        static Type ExternalType(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var full = name.Replace(':', '.');
            return EditorHooks.FindEngineOrEditorType(full) ?? GameDomain.FindTypeByName(full);
        }

        public partial struct SourceAssetIdentifier
        {
            public Type type;
            public string name;

            public SourceAssetIdentifier(Object asset)
            {
                if (asset == null) throw new ArgumentNullException(nameof(asset));
                type = asset.GetType();
                name = asset.name;
            }

            public SourceAssetIdentifier(Type type, string name)
            {
                if (type == null) throw new ArgumentNullException(nameof(type));
                if (name == null) throw new ArgumentNullException(nameof(name));
                if (string.IsNullOrEmpty(name)) throw new ArgumentException("The name is empty", nameof(name));
                this.type = type;
                this.name = name;
            }
        }
    }
}

namespace UnityEditor.AssetImporters
{
    /// <summary>Names the file extensions a ScriptedImporter class imports, those it may override
    /// the importer of, its version and its place in the import queue (Unity 6000.0).</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public partial class ScriptedImporterAttribute : Attribute
    {
        public bool AllowCaching;

        public ScriptedImporterAttribute(int version, string ext) => Init(version, new[] { ext }, null, 0);

        public ScriptedImporterAttribute(int version, string ext, int importQueueOffset) => Init(version, new[] { ext }, null, importQueueOffset);

        public ScriptedImporterAttribute(int version, string[] exts) => Init(version, exts, null, 0);

        public ScriptedImporterAttribute(int version, string[] exts, string[] overrideExts) => Init(version, exts, overrideExts, 0);

        public ScriptedImporterAttribute(int version, string[] exts, int importQueueOffset) => Init(version, exts, null, importQueueOffset);

        public ScriptedImporterAttribute(int version, string[] exts, string[] overrideExts, int importQueueOffset) =>
            Init(version, exts, overrideExts, importQueueOffset);

        void Init(int version, string[] exts, string[] overrideExts, int importQueueOffset)
        {
            this.version = version;
            importQueuePriority = importQueueOffset;
            fileExtensions = exts;
            overrideFileExtensions = overrideExts;
        }

        public int version { get; private set; }
        public int importQueuePriority { get; private set; }
        public string[] fileExtensions { get; private set; }
        public string[] overrideFileExtensions { get; private set; }
    }

    /// <summary>A project importer written in C#; Unbound runs it when an asset it imports loads.</summary>
    [global::UnityEngine.Scripting.@PreserveAttribute] public abstract partial class ScriptedImporter : AssetImporter
    {
        protected ScriptedImporter() { }

        public abstract void OnImportAsset(AssetImportContext ctx);

        [Unbound.EditorFaithful("Unity's default ScriptedImporter virtual method returns false")]
        public new virtual bool SupportsRemappedAssetType(Type type) => false;

        /// <summary>A scripted importer's settings are its own fields: the .meta is written when
        /// the importer is dirty, the fields whole, each where the file has it or after the last
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/importereditor
        /// importer.saveAndReimport, applyRevert.save and applyRevert.saveField).</summary>
        internal override bool UsesDirtyFlagForWrite => true;

        /// <summary>An import leaves the importer with the settings of its .meta: a field that was
        /// changed but not written, for want of the dirty mark, has the file's value again
        /// (tests/projects/importereditor importer.reimportFieldClean and applyRevert.saveField).</summary>
        internal override void Reimported() => ReloadSettings();

        /// <summary>The fields as the file's entries. Fields Unbound cannot write as the Editor
        /// does (managed references, whose data is a block of its own; a reference to an asset it
        /// cannot locate; a type its writer does not know) leave the file's fields as they are,
        /// and that is reported: the rest of the .meta is still written.</summary>
        internal override bool WriteCustomMeta(YText section)
        {
            var text = new System.Text.StringBuilder("ScriptedImporter:\n");
            var writer = new UnityYamlWriter.Writer(text, new Dictionary<Object, long>(), null, null, new AssetDatabaseRuntime.Locations());
            string problem = null;
            try { writer.Fields(this, GetType(), 1); }
            catch (NotSupportedException e) { problem = e.Message; }
            if (problem == null && writer.HasManagedReferences) problem = "its [SerializeReference] fields are not written yet";
            if (problem == null && text.ToString().Contains(UnityYamlWriter.Writer.UnlocatedReference)) problem = "it refers to an asset Unbound cannot locate";
            var fields = problem == null ? UnityYamlText.ParseTopLevel(text.ToString()).Get("ScriptedImporter") : null;
            if (problem == null && (fields == null || fields.Kind != YKind.Map)) return false;
            if (problem != null)
            {
                Debug.LogError($"{Log.DiagnosticPrefix}the fields of the importer of '{assetPath}' are left as its .meta has them: {problem}");
                return false;
            }
            for (int i = 0; i < fields.Keys.Count; i++) section.Set(fields.Keys[i], fields.Values[i]);
            return true;
        }

        /// <summary>Quietly serializes this ScriptedImporter's own fields for before/after change
        /// detection in <see cref="AssetPostprocessing.Preprocess"/> (null if fields are not writable).</summary>
        internal string SnapshotCustomFields()
        {
            var text = new System.Text.StringBuilder("ScriptedImporter:\n");
            var writer = new UnityYamlWriter.Writer(text, new Dictionary<Object, long>(), null, null, new AssetDatabaseRuntime.Locations());
            try { writer.Fields(this, GetType(), 1); }
            catch (NotSupportedException) { return null; }
            if (writer.HasManagedReferences) return null;
            var serialized = text.ToString();
            return serialized.Contains(UnityYamlWriter.Writer.UnlocatedReference) ? null : serialized;
        }

        /// <summary>Measured for scripted importers (tests/projects/importereditor importer.userData).</summary>
        internal override bool UserDataMarksDirty => true;
    }

    /// <summary>What a ScriptedImporter fills while it imports: the asset's objects and main object.</summary>
    public partial class AssetImportContext
    {
        internal readonly List<(string Identifier, Object Object)> m_Objects = new List<(string, Object)>();
        Object m_MainObject;

        internal AssetImportContext(string assetPath) { this.assetPath = assetPath; }

        public string assetPath { get; internal set; }

        public BuildTarget selectedBuildTarget => EditorUserBuildSettingsInfo.ActiveBuildTarget;

        public Object mainObject => m_MainObject;

        public void SetMainObject(Object obj)
        {
            if (obj == null) return;
            if (!m_Objects.Exists(o => o.Object == obj))
            {
                Debug.LogError($"Main object '{obj.name}' must be added to the asset with AddObjectToAsset first ({assetPath}).");
                return;
            }
            m_MainObject = obj;
        }

        public void AddObjectToAsset(string identifier, Object obj) => AddObjectToAsset(identifier, obj, null);

        public void AddObjectToAsset(string identifier, Object obj, Texture2D thumbnail)
        {
            if (obj == null)
            {
                Debug.LogError($"Cannot add a null object to the asset {assetPath} ('{identifier}').");
                return;
            }
            if (string.IsNullOrEmpty(identifier))
            {
                Debug.LogError($"Cannot add an object to the asset {assetPath} without an identifier.");
                return;
            }
            if (m_Objects.Exists(o => o.Identifier == identifier))
            {
                Debug.LogError($"The identifier '{identifier}' is already used in the asset {assetPath}.");
                return;
            }
            m_Objects.Add((identifier, obj));
            obj.IsPersistentAsset = true;
            // As in Unity: the first object added is the main object until one is set.
            if (m_MainObject == null) m_MainObject = obj;
        }

        public void GetObjects(List<Object> objects)
        {
            if (objects == null) throw new ArgumentNullException(nameof(objects));
            objects.Clear();
            foreach (var (_, o) in m_Objects) objects.Add(o);
        }

        // Dependencies recorded for artifact-cache invalidation when ScriptedImporterArtifactCache is active.
        const string Reimported = "records dependencies for ScriptedImporter artifact-cache invalidation";
        [Unbound.EditorFaithful(Reimported)] public void DependsOnSourceAsset(string path) => ScriptedImporterArtifactCache.RecordSourcePath(path);
        [Unbound.EditorFaithful(Reimported)] public void DependsOnSourceAsset(GUID guid) => ScriptedImporterArtifactCache.RecordSourceGuid(guid);
        [Unbound.EditorFaithful(Reimported)] public void DependsOnArtifact(GUID guid) => ScriptedImporterArtifactCache.RecordArtifactGuid(guid);
        [Unbound.EditorFaithful(Reimported)] public void DependsOnArtifact(string path) => ScriptedImporterArtifactCache.RecordArtifactPath(path);
        [Unbound.EditorFaithful(Reimported)] public void DependsOnCustomDependency(string dependency) => ScriptedImporterArtifactCache.RecordCustomDependency(dependency);

        public Object GetReferenceToAssetMainObject(string path)
        {
            ScriptedImporterArtifactCache.RecordArtifactPath(path);
            return AssetDatabase.LoadMainAssetAtPath(path);
        }

        public string GetOutputArtifactFilePath(string fileName)
        {
            var dir = ProjectInfo.UnboundPath("ImportArtifacts",
                AssetDatabase.AssetPathToGUID(assetPath));
            System.IO.Directory.CreateDirectory(dir);
            ScriptedImporterArtifactCache.RecordOutputArtifactFile(fileName);
            return System.IO.Path.Combine(dir, fileName);
        }

        public void LogImportError(string msg, Object obj = null)
        {
            ScriptedImporterArtifactCache.RecordImportError();
            Debug.LogError($"{assetPath}: {msg}", obj);
        }

        public void LogImportWarning(string msg, Object obj = null)
        {
            ScriptedImporterArtifactCache.RecordImportWarning(msg, obj);
            Debug.LogWarning($"{assetPath}: {msg}", obj);
        }
    }
}

namespace UnityEditor
{
    /// <summary>The active build target of the Play mode session (the --target the game runs for).</summary>
    internal static class EditorUserBuildSettingsInfo
    {
        internal static BuildTarget ActiveBuildTarget = BuildTarget.StandaloneLinux64;
        internal static BuildTargetGroup ActiveGroup = BuildTargetGroup.Standalone;
        internal static bool AllowHeadlessTargetSwitch;

        internal static void SetTargetGroup(string group)
        {
            switch (group)
            {
                case "Android": ActiveBuildTarget = BuildTarget.Android; ActiveGroup = BuildTargetGroup.Android; break;
                case "iOS":
                case "iPhone": ActiveBuildTarget = BuildTarget.iOS; ActiveGroup = BuildTargetGroup.iOS; break;
                case "WebGL": ActiveBuildTarget = BuildTarget.WebGL; ActiveGroup = BuildTargetGroup.WebGL; break;
                default: ActiveBuildTarget = BuildTarget.StandaloneLinux64; ActiveGroup = BuildTargetGroup.Standalone; break;
            }
        }
    }
}

namespace Unbound.Runtime
{
    using UnityEditor.AssetImporters;

    /// <summary>
    /// Imports assets whose .meta names a ScriptedImporter by running the project's importer, as the
    /// Editor does. Each object's file id is Unity's: an added GameObject's hierarchy (its own
    /// GameObject, components and children) by <see cref="HierarchyFileIds"/>; another object the one
    /// the .meta's name table lists for its identifier and class (tests/projects/shadergraph), else
    /// xxHash64 of <c>"Type:" + class + "->" + identifier + "0"</c> (measured in tests/projects/input,
    /// tests/projects/uxmlattributes). A reference no object answers to is empty.
    /// </summary>
    internal static class ScriptedImports
    {
        /// <summary>The project's ScriptedImporters by the extensions they declare (lowercase, no
        /// dot), each extension one importer alone declares (fileExtensions); the extensions it may
        /// override (overrideFileExtensions) in <see cref="s_OverridesByExtension"/>.</summary>
        static Dictionary<string, Type> s_ByExtension = new Dictionary<string, Type>(StringComparer.Ordinal);
        static Dictionary<string, List<Type>> s_OverridesByExtension = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
        /// <summary>The loaded project importers by the type hash an importer override names
        /// (<see cref="OverrideHash"/>).</summary>
        static Dictionary<string, Type> s_ByOverrideHash = new Dictionary<string, Type>(StringComparer.Ordinal);
        /// <summary>Extensions rejected because two or more ScriptedImporters declare them.</summary>
        static HashSet<string> s_Rejected = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Built-in UI Toolkit ScriptedImporters by extension (measured on Unity
        /// 6000.0.71f1: tests/projects/importerpick, tests/projects/uitkimporters).</summary>
        static readonly Dictionary<string, Type> s_BuiltinUiToolkitByExtension = new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            ["uss"] = typeof(UnityEditor.UIElements.StyleSheets.StyleSheetImporter),
            ["tss"] = typeof(UnityEditor.UIElements.StyleSheets.ThemeStyleSheetImporter),
            ["uxml"] = typeof(UnityEditor.UIElements.UIElementsViewImporter),
        };

        static string s_LastRegistrationProject;
        static string s_LastRegistrationPayload;
        static string s_LastRegistrationReply;
        static HashSet<string> s_AffectedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static bool MayAffectAsset(string path, string importer, string importerGuid, bool importerOverride)
        {
            if (importerOverride || !string.IsNullOrEmpty(importerGuid)
                || string.Equals(importer, "ScriptedImporter", StringComparison.Ordinal))
                return true;
            if (string.IsNullOrEmpty(path)) return false;
            var ext = System.IO.Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            if (ext[0] == '.') ext = ext.Substring(1);
            return s_AffectedExtensions.Contains(ext);
        }

        internal static void InvalidateRegistrationCache()
        {
            s_LastRegistrationProject = null;
            s_LastRegistrationPayload = null;
            s_LastRegistrationReply = null;
            AssetDatabaseRuntime.ClearInfoCache();
        }

        internal static void ClearDomainCache()
        {
            s_ByExtension.Clear();
            s_OverridesByExtension.Clear();
            s_ByOverrideHash.Clear();
            s_Rejected.Clear();
        }

        /// <summary>The hash an importer override (<c>importerOverride:</c> <c>scriptedImporterType</c>)
        /// names a ScriptedImporter class by: Hash128 of "assembly:namespace:class" (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/importselfload set_override.meta "Assembly-CSharp-Editor::OverImporter",
        /// spaced.meta "Assembly-CSharp-Editor:ProbeImporters:SpacedImporter"). Null for a nested or
        /// generic class, whose form is not measured.</summary>
        internal static string OverrideHash(Type type)
        {
            if (type == null || type.IsNested || type.IsGenericType) return null;
            return Hash128.Compute(type.Assembly.GetName().Name + ":" + (type.Namespace ?? "") + ":" + type.Name).ToString();
        }

        /// <summary>The loaded project importer an override's type hash names, or null.</summary>
        internal static Type ForOverrideHash(string hash) =>
            hash != null && s_ByOverrideHash.TryGetValue(hash.ToLowerInvariant(), out var type) ? type : null;

        /// <summary>The extensions a project's ScriptedImporter declares that Unity imports natively:
        /// the native importer's, the ScriptedImporter imports them through an override only.</summary>
        static HashSet<string> s_NativeDeclared = new HashSet<string>(StringComparer.Ordinal);

        internal static void SetNativeDeclared(IEnumerable<string> extensions) =>
            s_NativeDeclared = new HashSet<string>(extensions, StringComparer.Ordinal);

        internal static void SetRejected(IEnumerable<string> extensions) =>
            s_Rejected = new HashSet<string>(extensions, StringComparer.Ordinal);

        static string ExtensionOf(string path) => System.IO.Path.GetExtension(path ?? "").TrimStart('.').ToLowerInvariant();

        /// <summary>The ScriptedImporter class declared for a path's extension (a project importer,
        /// or on measured releases a built-in UI Toolkit importer unless rejected), or null.</summary>
        internal static Type ForExtension(string path)
        {
            var ext = ExtensionOf(path);
            if (ext.Length == 0) return null;
            if (s_ByExtension.TryGetValue(ext, out var type)) return type;
            if (Compat.UiToolkitScriptedImportersMeasured && !s_Rejected.Contains(ext)
                && s_BuiltinUiToolkitByExtension.TryGetValue(ext, out var builtin))
                return builtin;
            return null;
        }

        /// <summary>The ScriptedImporter classes that name a path's extension among the ones they can
        /// override, by type name.</summary>
        internal static IReadOnlyList<Type> OverridesForExtension(string path)
        {
            var ext = ExtensionOf(path);
            return ext.Length > 0 && s_OverridesByExtension.TryGetValue(ext, out var types) ? types : Array.Empty<Type>();
        }

        /// <summary>The extensions an importer's attribute declares, as Unity's
        /// ScriptedImporter.GetHandledExtensionsByImporter takes them: each without its dots, once,
        /// true for one it imports by default (fileExtensions), false for one it can override
        /// (overrideFileExtensions, unless also among the former). Lowercase.</summary>
        static SortedDictionary<string, bool> HandledExtensions(ScriptedImporterAttribute attribute)
        {
            var handled = new SortedDictionary<string, bool>(StringComparer.Ordinal);
            foreach (var raw in attribute.fileExtensions ?? Array.Empty<string>())
            {
                var ext = (raw ?? "").Trim('.').ToLowerInvariant();
                if (ext.Length > 0) handled[ext] = true;
            }
            foreach (var raw in attribute.overrideFileExtensions ?? Array.Empty<string>())
            {
                var ext = (raw ?? "").Trim('.').ToLowerInvariant();
                if (ext.Length > 0 && !handled.ContainsKey(ext)) handled[ext] = false;
            }
            return handled;
        }

        /// <summary>Collects the extensions the loaded ScriptedImporter classes declare and gives
        /// them to the native side, which then picks a file's importer by its extension, as the Editor
        /// does (tests/projects/importerpick); the first time, the `.meta` files naming another
        /// ScriptedImporter than their extension's are written with that importer's section at its
        /// defaults, as the Editor writes them when the project opens (importerpick open.*); a
        /// `.meta` setting an importer override keeps its importer (<see cref="ImportsAsset(string, long, string, bool)"/>).
        /// An extension more than one importer declares is rejected for all of them, with the error
        /// Unity's ScriptedImporter.RegisterScriptedImporters logs (its files then get their native
        /// importer, or the DefaultImporter). An extension Unity imports natively stays the native
        /// importer's, warned (the Manual's ScriptedImporters page). Unbound runs a project's
        /// importers from C# scripts only: one of a plug-in DLL is not registered, with a warning
        /// (the `.meta`'s importer then decides, as before).
        /// For the measured release families only (Compat.ScriptedImporterSelectionMeasured):
        /// elsewhere the `.meta` decides, as before.</summary>
        internal static void RegisterExtensions(bool rewriteStale, IReadOnlyList<Type> scannedGameImporters = null)
        {
            if (!Compat.ScriptedImporterSelectionMeasured) return;
            List<Type> types;
            if (scannedGameImporters != null)
            {
                types = new List<Type>(s_EngineImporterTypes.Length + scannedGameImporters.Count);
                types.AddRange(s_EngineImporterTypes);
                foreach (var type in scannedGameImporters)
                    if (!types.Contains(type)) types.Add(type);
            }
            else
            {
                types = ImporterTypes(GameDomain.Assemblies());
            }
            var selection = Select(types, type => GameDomain.ScriptOf(type) is { FileId: 11500000 });
            foreach (var error in selection.Errors) Debug.LogError(error);
            foreach (var (ext, type) in selection.Plugin)
                if (type.Assembly != typeof(ScriptedImporter).Assembly)
                    Debug.LogWarning($"{Log.DiagnosticPrefix}the ScriptedImporter {type.FullName} declares the extension '.{ext}' from a plug-in assembly: Unbound does not pick it by the extension (an asset's .meta decides)");
            var byExtension = selection.ByExtension;
            var overrides = selection.Overrides;
            var unsupported = new SortedSet<string>(selection.Plugin.Keys, StringComparer.Ordinal);
            var scripts = new Dictionary<string, object>(StringComparer.Ordinal);
            var loaded = new SortedSet<string>(StringComparer.Ordinal);
            var byHash = new Dictionary<string, Type>(StringComparer.Ordinal);
            var hashes = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var type in types)
                if (GameDomain.ScriptOf(type) is { FileId: 11500000 } own)
                {
                    loaded.Add(own.Guid);
                    if (OverrideHash(type) is { } hash)
                    {
                        byHash[hash] = type;
                        // Any of the class's script files a `.meta` names stands for it.
                        hashes[hash] = new { guid = own.Guid, fileId = own.FileId, scripts = GameDomain.ScriptGuidsOf(type) };
                    }
                }
            foreach (var (ext, type) in byExtension)
                if (GameDomain.ScriptOf(type) is { } own) scripts[ext] = new { guid = own.Guid, fileId = own.FileId };
            var payload = System.Text.Json.JsonSerializer.Serialize(new { extensions = scripts, unsupported, rejected = selection.Rejected, loaded, overrides = hashes });
            string reply;
            bool reusedReply = false;
            if (!rewriteStale
                && s_LastRegistrationReply != null
                && string.Equals(s_LastRegistrationProject, ProjectInfo.ProjectPath, StringComparison.Ordinal)
                && string.Equals(s_LastRegistrationPayload, payload, StringComparison.Ordinal))
            {
                reply = s_LastRegistrationReply;
                reusedReply = true;
            }
            else
            {
                Unbound.Editor.EditorSession.InvalidatePlayModeRamCache();
                AssetDatabaseRuntime.ClearInfoCache();
                try { reply = Native.Call("scripted-importers", payload); }
                catch (InvalidOperationException) // No native side (tests).
                {
                    s_ByExtension = byExtension;
                    s_OverridesByExtension = overrides;
                    s_ByOverrideHash = byHash;
                    s_Rejected = new HashSet<string>(selection.Rejected, StringComparer.Ordinal);
                    s_AffectedExtensions = BuildAffectedExtensions(byExtension, overrides, selection.Rejected, unsupported);
                    SetNativeDeclared(Array.Empty<string>());
                    return;
                }
            }
            using var json = System.Text.Json.JsonDocument.Parse(reply);
            var nativeDeclared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var native in json.RootElement.GetProperty("native").EnumerateArray())
            {
                var ext = native.GetString();
                nativeDeclared.Add(ext);
                if (!byExtension.Remove(ext, out var type)) continue;
                Debug.LogWarning($"{Log.DiagnosticPrefix}the ScriptedImporter {type.FullName} declares the extension '.{ext}', which Unity imports natively: the native importer imports its files (\"Scripted importers can't handle a file extension that Unity already natively handles\", Unity Manual; overrideFileExtensions can add it)");
            }
            s_ByExtension = byExtension;
            s_OverridesByExtension = overrides;
            s_ByOverrideHash = byHash;
            s_Rejected = new HashSet<string>(selection.Rejected, StringComparer.Ordinal);
            s_AffectedExtensions = BuildAffectedExtensions(byExtension, overrides, selection.Rejected, unsupported);
            SetNativeDeclared(nativeDeclared);
            // The files the project's opening left without a .meta, whose importer the scripts
            // decide, imported by the engine now (importerpick open/New.*).
            bool hasFound = json.RootElement.TryGetProperty("found", out var found) && found.GetArrayLength() > 0;
            if (hasFound)
                UnityEditor.AssetDatabase.ApplyFound(found.GetRawText());
            if (!reusedReply)
                UnityEditor.AssetDatabase.ReseedRuntimeInfoCacheAfterScriptedRegistration();
            if (!reusedReply && !hasFound)
            {
                s_LastRegistrationProject = ProjectInfo.ProjectPath;
                s_LastRegistrationPayload = payload;
                s_LastRegistrationReply = reply;
            }
            if (!rewriteStale) return;
            foreach (var path in json.RootElement.GetProperty("stale").EnumerateArray())
                WriteOwnSection(path.GetString());
        }

        /// <summary>Engine-assembly ScriptedImporter types (immutable across domain reloads).</summary>
        static readonly Type[] s_EngineImporterTypes = CollectImporterTypes(typeof(ScriptedImporter).Assembly).ToArray();

        internal static bool IsScriptedImporterType(Type type) =>
            type != null && !type.IsAbstract && typeof(ScriptedImporter).IsAssignableFrom(type)
            && type.IsDefined(typeof(ScriptedImporterAttribute), false);

        static List<Type> CollectImporterTypes(System.Reflection.Assembly assembly)
        {
            var types = new List<Type>();
            Type[] all;
            try { all = assembly.GetTypes(); }
            catch (System.Reflection.ReflectionTypeLoadException e) { all = Array.FindAll(e.Types, t => t != null); }
            foreach (var type in all)
                if (IsScriptedImporterType(type)) types.Add(type);
            return types;
        }

        /// <summary>The ScriptedImporter classes Unity's TypeCache gives RegisterScriptedImporters:
        /// the concrete ones with the attribute, the Editor's own (SpeedTree9Importer) with those of
        /// the game's assemblies, so an extension a project's importer declares too is rejected for
        /// both.</summary>
        internal static List<Type> ImporterTypes(IEnumerable<System.Reflection.Assembly> domain)
        {
            var types = new List<Type>(s_EngineImporterTypes);
            var engineAssembly = typeof(ScriptedImporter).Assembly;
            var seen = new HashSet<System.Reflection.Assembly> { engineAssembly };
            foreach (var assembly in domain)
            {
                if (assembly == null || !seen.Add(assembly)) continue;
                types.AddRange(CollectImporterTypes(assembly));
            }
            return types;
        }

        static void Add(IDictionary<string, List<Type>> map, string ext, Type type)
        {
            if (!map.TryGetValue(ext, out var list)) map[ext] = list = new List<Type>();
            list.Add(type);
        }

        /// <summary>Which of a project's ScriptedImporter classes imports each extension, as Unity's
        /// ScriptedImporter.RegisterScriptedImporters decides: an extension two or more declare
        /// (fileExtensions) is rejected for all of them, with its error; one an importer of a plug-in
        /// (not <paramref name="isScript"/>) alone declares is listed apart; the extensions
        /// importers of scripts can override, by type name.</summary>
        internal static Selection Select(IEnumerable<Type> importers, Func<Type, bool> isScript)
        {
            var types = new List<Type>(importers);
            types.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));
            var autoselect = new SortedDictionary<string, List<Type>>(StringComparer.Ordinal);
            var selection = new Selection();
            foreach (var type in types)
            {
                var attribute = (ScriptedImporterAttribute)type.GetCustomAttributes(typeof(ScriptedImporterAttribute), false)[0];
                bool script = isScript(type);
                var handled = HandledExtensions(attribute);
                if (handled.Count == 0) selection.Errors.Add($"The ScriptedImporter {type.FullName} does not provide any non-null file extension.");
                foreach (var (ext, isDefault) in handled)
                {
                    if (isDefault) Add(autoselect, ext, type);
                    else if (script) Add(selection.Overrides, ext, type);
                }
            }
            foreach (var (ext, declaring) in autoselect)
            {
                if (declaring.Count > 1)
                {
                    var rejected = string.Join(", ", declaring.ConvertAll(t => $"{t.FullName} (assembly: {GameDomain.ModulePath(t.Module)})"));
                    selection.Errors.Add(string.Format("Multiple scripted importers are targeting the extension '{0}' and have all been rejected: {1} ", ext, rejected));
                    selection.Rejected.Add(ext);
                }
                else if (isScript(declaring[0])) selection.ByExtension[ext] = declaring[0];
                else selection.Plugin[ext] = declaring[0];
            }
            return selection;
        }

        internal sealed class Selection
        {
            public readonly Dictionary<string, Type> ByExtension = new Dictionary<string, Type>(StringComparer.Ordinal);
            public readonly Dictionary<string, List<Type>> Overrides = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
            public readonly SortedDictionary<string, Type> Plugin = new SortedDictionary<string, Type>(StringComparer.Ordinal);
            public readonly List<string> Errors = new List<string>();
            public readonly SortedSet<string> Rejected = new SortedSet<string>(StringComparer.Ordinal);
        }

        /// <summary>The `.meta` of <paramref name="path"/> written with its importer's section at
        /// its defaults (the ScriptedImporter its extension's).</summary>
        internal static void WriteOwnSection(string path)
        {
            UnityEditor.AssetImporter.Evict(path);
            if (UnityEditor.AssetImporter.GetAtPath(path) is not ScriptedImporter importer || !UnityEditor.AssetDatabase.Editable(path)) return;
            var meta = UnityEditor.AssetDatabase.FileOf(path) + ".meta";
            try
            {
                var text = System.IO.File.ReadAllText(meta);
                var written = AssetPaths.WithImporterSection(text, FreshSection(importer));
                if (written == text) return;
                System.IO.File.WriteAllText(meta, written);
                UnityEditor.ProjectImports.Wrote(meta);
                if (Native.IsReady)
                    try { Native.Call("asset-header", System.Text.Json.JsonSerializer.Serialize(new { path })); } catch (Exception) { }
                AssetDatabaseRuntime.InvalidateInfo(null, path);
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
            {
                Debug.LogError($"Unbound: writing the .meta of {path}: {e.Message}");
            }
            UnityEditor.AssetImporter.Evict(path);
        }

        static HashSet<string> BuildAffectedExtensions(
            Dictionary<string, Type> byExtension,
            Dictionary<string, List<Type>> overrides,
            IEnumerable<string> rejected,
            IEnumerable<string> unsupported)
        {
            var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "uxml", "uss", "tss" };
            foreach (var ext in byExtension.Keys) affected.Add(ext);
            foreach (var ext in overrides.Keys) affected.Add(ext);
            foreach (var ext in rejected) affected.Add(ext);
            foreach (var ext in unsupported) affected.Add(ext);
            return affected;
        }

        static bool IsBuiltinUiToolkitImporter(Type type)
        {
            foreach (var builtin in s_BuiltinUiToolkitByExtension.Values)
                if (builtin == type) return true;
            return false;
        }

        /// <summary>The script reference (<c>guid</c>, <c>fileID</c>, YAML <c>type</c>: 3 for a
        /// project script, 0 for a built-in default-resources script) of a ScriptedImporter class,
        /// or null.</summary>
        internal static (string Guid, long FileId, int ScriptType)? ScriptOf(Type type)
        {
            if (type == null) return null;
            if (GameDomain.ScriptOf(type) is { } project) return (project.Guid, project.FileId, 3);
            if (Compat.UiToolkitScriptedImportersMeasured && IsBuiltinUiToolkitImporter(type) && EngineScripts.ScriptOf(type) is { } builtin)
                return (builtin.Guid, builtin.FileId, 0);
            return null;
        }

        /// <summary>A ScriptedImporter's section of a `.meta` as the Editor writes it for an importer
        /// whose file's `.meta` names another one: the ScriptedImporter keys, its script, its fields
        /// (importerpick open.Other.foo, labels.Default.foo; uitkimporters).</summary>
        internal static string FreshSection(ScriptedImporter importer)
        {
            if (importer == null) return null;
            var script = ScriptOf(importer.GetType());
            if (script == null) return null;
            var section = UnityYamlText.ParseTopLevel("ScriptedImporter:\n  internalIDToNameTable: []\n  externalObjects: {}\n  serializedVersion: 2\n"
                + "  userData: \n  assetBundleName: \n  assetBundleVariant: \n  script: {fileID: " + script.Value.FileId
                + ", guid: " + script.Value.Guid + ", type: " + script.Value.ScriptType + "}\n");
            var body = section.Get("ScriptedImporter");
            importer.WriteCustomMeta(body);
            return UnityYamlText.WriteTopLevel(section);
        }

        /// <summary>A fresh `.meta` section for <paramref name="importerType"/> at its default field
        /// values, or null if its script cannot be resolved.</summary>
        internal static string FreshSection(Type importerType)
        {
            if (importerType == null || importerType.IsAbstract || !typeof(ScriptedImporter).IsAssignableFrom(importerType)) return null;
            if (ScriptOf(importerType) == null) return null;
            ScriptedImporter instance;
            using (ObjectRegistry.AsAssets())
                instance = (ScriptedImporter)ObjectConstruction.CreateWithBacking(importerType);
            try { return FreshSection(instance); }
            finally { Object.DestroyImmediate(instance); }
        }

        /// <summary>True while a project's importer runs: the engine's own import, not the game,
        /// is asking (members that warn when a game relies on them stay quiet then).</summary>
        [ThreadStatic] static int s_Importing;
        internal static bool Importing => s_Importing > 0;

        /// <summary>Marks the code inside as a project importer's (objects it makes belong to the asset).</summary>
        internal static ImportScope Scope()
        {
            s_Importing++;
            return default;
        }

        internal readonly struct ImportScope : IDisposable
        {
            public void Dispose() => s_Importing--;
        }

        /// <summary>
        /// Whether the ScriptedImporter a .meta names imports the asset at <paramref name="path"/>:
        /// when its class names the file's extension among those it imports, or when the .meta sets
        /// an importer override (<paramref name="overridden"/>); otherwise the extension's own
        /// importer imports it, the .meta as it is (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/importselfload Mismatch.json: a TextAsset, Override.ovr2: an override
        /// extension without an override set, a DefaultAsset). A class that cannot be resolved, or
        /// without the attribute, keeps the .meta's importer (its import then says why it fails).
        /// Other releases keep the .meta's importer (Compat.ScriptedImporterSelectionMeasured).
        /// </summary>
        internal static bool ImportsAsset(string script, long scriptFileId, string path, bool overridden) =>
            overridden || !Compat.ScriptedImporterSelectionMeasured || string.IsNullOrEmpty(script)
            || ImportsAsset(GameDomain.ResolveScript(script, scriptFileId), path, overridden: false);

        static bool IsSpecialDefaultImportedFolder(string path) =>
            !string.IsNullOrEmpty(path) && (
                path.StartsWith("Assets/StreamingAssets/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/WebGLTemplates/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/WebPlayerTemplates/", StringComparison.OrdinalIgnoreCase));

        /// <summary><see cref="ImportsAsset(string, long, string, bool)"/> of an importer class.</summary>
        internal static bool ImportsAsset(Type type, string path, bool overridden)
        {
            if (overridden || !Compat.ScriptedImporterSelectionMeasured) return true;
            if (IsSpecialDefaultImportedFolder(path)) return false;
            if (type?.GetCustomAttributes(typeof(ScriptedImporterAttribute), false) is not { Length: > 0 } attributes) return true;
            var extension = System.IO.Path.GetExtension(path ?? "").TrimStart('.');
            var lower = extension.ToLowerInvariant();
            if (s_NativeDeclared.Contains(lower) || s_Rejected.Contains(lower)) return false;
            foreach (var declared in ((ScriptedImporterAttribute)attributes[0]).fileExtensions ?? Array.Empty<string>())
                if (string.Equals(declared?.Trim('.'), extension, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>An instance of a ScriptedImporter class with the settings its .meta stores.</summary>
        internal static ScriptedImporter CreateImporter(string script, long scriptFileId, string path, string guid, YNode settings)
        {
            var type = string.IsNullOrEmpty(script) ? null : GameDomain.ResolveScript(script, scriptFileId);
            if (type == null || !typeof(ScriptedImporter).IsAssignableFrom(type) || type.IsAbstract)
                throw new InvalidOperationException($"its ScriptedImporter (script {script}) is not a loaded importer class");
            ScriptedImporter importer;
            using (ObjectRegistry.AsAssets())
                importer = (ScriptedImporter)ObjectConstruction.CreateWithBacking(type);
            importer.m_AssetPath = path;
            importer.ReadExternalObjects(settings);
            if (settings != null)
            {
                new YamlReader(new LoadedFile { Guid = guid, Path = path }, metaNames: true).ReadScriptObject(importer, settings);
                importer.userData = settings.Get("userData")?.Scalar ?? "";
                importer.ReadBundle(settings);
            }
            return importer;
        }

        internal static LoadedFile Import(AssetDatabaseRuntime.AssetInfo info)
        {
            var importerType = string.IsNullOrEmpty(info.Importer) ? null : GameDomain.ResolveScript(info.Importer, info.ImporterFileId);
            if (importerType != null && typeof(ScriptedImporter).IsAssignableFrom(importerType) && !importerType.IsAbstract
                && ScriptedImporterArtifactCache.TryLoad(info, importerType, out var cached))
            {
                return cached;
            }

            var settings = Native.LoadDocuments("meta:" + info.Guid);
            string ctxPath = !System.IO.File.Exists(info.Path) && !string.IsNullOrEmpty(info.File) && System.IO.File.Exists(info.File)
                ? info.File
                : info.Path;
            var ctx = new AssetImportContext(ctxPath);
            bool mutatedByPreprocess = false;
            int writeGenBefore = UnityEditor.ProjectImports.WriteGeneration;
            ScriptedImporter importer;
            ScriptedImporterArtifactCache.DependencyRecorder recorded;
            using (var recordScope = ScriptedImporterArtifactCache.BeginRecording(info.Guid, info.Path))
            {
                recorded = recordScope.Recorder;
                importer = CreateImporter(info.Importer, info.ImporterFileId, info.Path, info.Guid, settings.Count > 0 ? settings[0].Body : null);
                using (Scope())
                using (UnityEditor.AssetImporter.Importing(info.Path, importer))
                using (ObjectRegistry.AsAssets())
                {
                    // Every asset's import starts with OnPreprocessAsset (matches the Unity 6000.0.71f1
                    // Editor, tests/projects/assetpostprocessors Calm.st9), on the importer that imports it.
                    // Loading the asset from its own import (OnImportAsset, the postprocessors of the
                    // textures it generates) gives nothing, without an error (tests/projects/importselfload
                    // first.import, first.post: a PSD importer's sprite postprocessors load the PSD).
                    using (AssetDatabaseRuntime.ImportCallbacks(info.Guid))
                    {
                        if (!UnityEditor.AssetPostprocessing.Preprocessed(info.Path))
                        {
                            string fieldsBefore = importer.SnapshotCustomFields();
                            string userDataBefore = importer.userData;
                            AssetPostprocessorHooks.Run(UnityEditor.AssetPostprocessing.Hooks("OnPreprocessAsset"),
                                new ImportSession(info.Path, ctx, importer), Array.Empty<object>());
                            if (fieldsBefore != importer.SnapshotCustomFields() || userDataBefore != importer.userData)
                                mutatedByPreprocess = true;
                        }
                        try
                        {
                            importer.OnImportAsset(ctx);
                        }
                        catch
                        {
                            ScriptedImporterArtifactCache.RecordUnhandledException();
                            ScriptedImporterArtifactCache.InvalidateAsset(info.Guid);
                            throw;
                        }
                    }
                }
            }
            foreach (var (_, obj) in ctx.m_Objects) MarkImported(obj);
            var file = new LoadedFile { MainObject = ctx.mainObject, UnknownFileIds = true };
            var table = settings.Count > 0 ? NameTable(settings[0].Body) : null;
            var repeated = new List<(string Key, string Type)>();
            var inHierarchy = HierarchyFileIds(ctx.m_Objects, file.Objects, repeated);
            foreach (var (key, type) in repeated)
            {
                var warnMsg = $"Identifier uniqueness violation: 'Name:{key}, Type:{type}'. Multiple Objects with the same name/type are generated by this Importer. There is no guarantee that subsequent imports of this asset will properly re-link to these targets.";
                recorded.Warnings.Add((warnMsg, null));
                Debug.LogWarning($"{info.Path}: {warnMsg}", null);
            }
            foreach (var (identifier, obj) in ctx.m_Objects)
                if (!inHierarchy.Contains(obj)) file.Objects[FileId(identifier, obj, table)] = obj;
            // The main object takes the asset's file name, whatever the importer named it
            // (measured: tests/projects/svgsprites, a GameObject the importer names "transform"), after
            // its hierarchy's file ids are derived from the importer's names. A Shader keeps the name
            // its source declares, which Shader.Find looks up (tests/projects/shadergraph).
            if (ctx.mainObject != null && !(ctx.mainObject is Shader))
                ctx.mainObject.m_Name = System.IO.Path.GetFileNameWithoutExtension(info.Path);

            bool wroteExternal = UnityEditor.ProjectImports.WriteGeneration != writeGenBefore;
            if (!mutatedByPreprocess && !wroteExternal && importerType != null)
                ScriptedImporterArtifactCache.TrySave(info, importerType, importer, file, recorded);
            else
                ScriptedImporterArtifactCache.InvalidateAsset(info.Guid);
            return file;
        }

        /// <summary>The flags an imported object has once its importer returns (not while it runs):
        /// NotEditable added to each object, and to a GameObject's hierarchy, whose components are
        /// also HideInHierarchy; flags the importer set stay (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/toolapis imported.*).</summary>
        internal static void MarkImported(Object obj)
        {
            if (obj == null) return;
            if (!(obj is GameObject go))
            {
                obj.hideFlags |= HideFlags.NotEditable;
                UnityEditor.EditorUtility.ClearDirty(obj);
                return;
            }
            var components = new List<Component>();
            var flags = new List<HideFlags>();
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
            {
                // A GameObject's flags pass to its components: the components' own are put back.
                components.Clear();
                flags.Clear();
                foreach (var component in t.gameObject.GetComponents<Component>())
                    if (component != null)
                    {
                        components.Add(component);
                        flags.Add(component.hideFlags);
                    }
                t.gameObject.hideFlags |= HideFlags.NotEditable;
                UnityEditor.EditorUtility.ClearDirty(t.gameObject);
                for (int i = 0; i < components.Count; i++)
                {
                    components[i].hideFlags = flags[i] | HideFlags.HideInHierarchy | HideFlags.NotEditable;
                    UnityEditor.EditorUtility.ClearDirty(components[i]);
                }
            }
        }

        /// <summary>
        /// File ids of the hierarchies of the added GameObjects, into <paramref name="into"/>; returns
        /// the objects given one. Each added GameObject without an added ancestor roots a hierarchy
        /// whose path is its identifier and name (<c>"Top/Tree"</c>); a child's path adds its name, a
        /// component's its class name (<c>"Top/Tree/LOD0/MeshRenderer"</c>; a script component's
        /// <c>"MonoBehaviour-"</c> and its script class, <c>"Top/Holder/MonoBehaviour-Probe.Names.NamedMarker"</c>). An object's id is xxHash64
        /// of <c>"Type:" + class + "->" + path + index</c>, the index the first one (from 0) not taken
        /// yet, in depth-first order: the GameObject, its components, then its children. Names are
        /// those when the importer returns (before the main object takes the asset's name); a child
        /// added under its own identifier keeps its hierarchy id and the name table does not apply.
        /// Each path and class that more than one object shares goes once into
        /// <paramref name="repeated"/> (the Editor warns about it). Matches the Unity 6000.0.71f1
        /// Editor (tests/projects/scriptedfileids HierarchyControl).
        /// </summary>
        internal static HashSet<Object> HierarchyFileIds(List<(string Identifier, Object Obj)> added, Dictionary<long, Object> into,
            List<(string Key, string Type)> repeated = null)
        {
            var given = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            var addedObjects = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            foreach (var (_, obj) in added) addedObjects.Add(obj);
            foreach (var (identifier, obj) in added)
            {
                if (!(obj is GameObject go) || given.Contains(go) || HasAddedAncestor(go.transform, addedObjects)) continue;
                Walk(go.transform, identifier + "/" + go.m_Name, into, given, repeated);
            }
            return given;
        }

        static bool HasAddedAncestor(Transform t, HashSet<Object> added)
        {
            for (var p = t.parent; p != null; p = p.parent)
                if (added.Contains(p.gameObject)) return true;
            return false;
        }

        static void Walk(Transform t, string path, Dictionary<long, Object> into, HashSet<Object> given, List<(string, string)> repeated)
        {
            var go = t.gameObject;
            Assign(go, "GameObject", path, into, given, repeated);
            foreach (var component in go.GetComponents<Component>())
            {
                if (component == null) continue;
                var type = NativeClassName(component);
                // A script names its class with its namespace: "MonoBehaviour-Probe.Names.NamedMarker".
                var segment = IsScriptObject(component) ? type + "-" + component.GetType().FullName : type;
                Assign(component, type, path + "/" + segment, into, given, repeated);
            }
            for (int i = 0; i < t.childCount; i++)
            {
                var child = t.GetChild(i);
                Walk(child, path + "/" + child.gameObject.m_Name, into, given, repeated);
            }
        }

        static void Assign(Object obj, string type, string key, Dictionary<long, Object> into, HashSet<Object> given, List<(string, string)> repeated)
        {
            for (int index = 0; ; index++)
            {
                long id = (long)XxHash64(System.Text.Encoding.UTF8.GetBytes("Type:" + type + "->" + key + index.ToString(CultureInfo.InvariantCulture)));
                if (into.ContainsKey(id)) continue;
                into[id] = obj;
                given.Add(obj);
                if (index == 1) repeated?.Add((key, type));
                return;
            }
        }

        /// <summary>The derived leaf-asset file id for an import identifier; hierarchy ids remain separate.</summary>
        internal static long FileId(string identifier, Object obj) =>
            (long)XxHash64(System.Text.Encoding.UTF8.GetBytes("Type:" + NativeClassName(obj) + "->" + identifier + "0"));

        /// <summary>The native class name: scripts' objects are MonoBehaviours to the serializer.</summary>
        static string NativeClassName(Object obj) => UnityEditor.ObjectNames.GetClassName(obj);

        /// <summary>
        /// The file id of an object added under <paramref name="identifier"/> when the asset's .meta
        /// lists names: an entry for the identifier and the object's class gives its file id, which
        /// replaces the derived one (a reference by the derived id is then empty); an entry for
        /// another class is ignored. Matches the Unity 6000.0.71f1 Editor (tests/projects/shadergraph:
        /// a graph whose .meta maps <c>4800000: MainAsset</c>, as older Shader Graph assets do).
        /// </summary>
        internal static long FileId(string identifier, Object obj, List<(int ClassId, long FileId, string Name)> table)
        {
            if (table != null)
                foreach (var (classId, fileId, name) in table)
                    if (name == identifier && IsOfClass(obj, classId)) return fileId;
            return FileId(identifier, obj);
        }

        /// <summary>The .meta's names of an importer's objects: <c>fileIDToRecycleName</c>
        /// (<c>fileID: name</c>, the class being <c>fileID / 100000</c>) and
        /// <c>internalIDToNameTable</c> (<c>- first: {classID: fileID}, second: name</c>).
        /// Matches the measured schema precedence in tests/projects/scriptedidentity (Unity 6000.0.71f1).</summary>
        internal static List<(int ClassId, long FileId, string Name)> NameTable(YNode settings)
        {
            List<(int, long, string)> table = null;
            var named = settings?.Get("internalIDToNameTable");
            if (named != null && named.Kind == YKind.Seq)
                foreach (var entry in named.Items)
                {
                    var first = entry.Get("first");
                    if (first == null || first.Kind != YKind.Map) continue;
                    var name = entry.Get("second")?.AsString() ?? "";
                    for (int i = 0; i < first.Keys.Length; i++)
                        if (int.TryParse(first.Keys[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var classId)
                            && first.Values[i].Kind == YKind.Scalar
                            && long.TryParse(first.Values[i].Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fileId))
                            (table ??= new List<(int, long, string)>()).Add((classId, fileId, name));
                }
            // Current entries take precedence. Old schemas fill missing class/name pairs in
            // numeric file-id order (tests/projects/scriptedidentity, Unity 6000.0.71f1).
            var legacy = settings?.Get("fileIDToRecycleName");
            var version = settings?.Get("serializedVersion")?.AsInt() ?? 1;
            if (version <= 1 && legacy != null && legacy.Kind == YKind.Map)
            {
                var ordered = new SortedDictionary<long, string>();
                for (int i = 0; i < legacy.Keys.Length; i++)
                    if (long.TryParse(legacy.Keys[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                        ordered[id] = legacy.Values[i].AsString();
                foreach (var pair in ordered)
                    (table ??= new List<(int, long, string)>()).Add(((int)(pair.Key / LegacyClassStride), pair.Key, pair.Value));
            }
            return table;
        }

        /// <summary>Legacy file ids are <c>classID * 100000</c> (+2 for each further object of the class).</summary>
        internal const long LegacyClassStride = 100000;

        static bool IsScriptObject(Object obj) => UnityEditor.ObjectNames.IsScriptObject(obj);

        static bool IsOfClass(Object obj, int classId)
        {
            if (IsScriptObject(obj)) return classId == EngineTypes.MonoBehaviourId;
            var type = EngineTypes.ForClassId(classId, "", warn: false);
            if (type != null) return obj.GetType() == type;
            // A class can have a public managed type before its serialized fields are supported.
            // Leaf asset identity uses the release's existing class catalog independently of loaders.
            var concrete = obj.GetType();
            if (obj is GameObject || obj is Component || !EditorHooks.IsEngineOrEditorAssembly(concrete.Assembly)) return false;
            lock (s_ClassTableLock)
            {
                var release = ProjectInfo.UnityVersion;
                if (!s_ClassTableLoaded || s_ClassTableRelease != release)
                {
                    s_ClassTable = ClassCoverage.UnityTable(release);
                    s_ClassTableRelease = release;
                    s_ClassTableLoaded = true;
                }
                return s_ClassTable != null && s_ClassTable.TryGetValue(classId, out var entry) && entry.Name == concrete.Name;
            }
        }

        static readonly object s_ClassTableLock = new object();
        static bool s_ClassTableLoaded;
        static string s_ClassTableRelease;
        static SortedDictionary<int, ClassCoverage.UnityClass> s_ClassTable;

        /// <summary>xxHash64 with seed 0.</summary>
        internal static ulong XxHash64(byte[] data)
        {
            const ulong P1 = 11400714785074694791UL, P2 = 14029467366897019727UL, P3 = 1609587929392839161UL,
                P4 = 9650029242287828579UL, P5 = 2870177450012600261UL;
            static ulong Rotl(ulong x, int r) => System.Numerics.BitOperations.RotateLeft(x, r);
            static ulong Round(ulong acc, ulong input) => Rotl(acc + input * P2, 31) * P1;
            static ulong Merge(ulong acc, ulong value) => (acc ^ Round(0, value)) * P1 + P4;
            int n = data.Length, i = 0;
            ulong h;
            if (n >= 32)
            {
                ulong v1 = unchecked(P1 + P2), v2 = P2, v3 = 0, v4 = unchecked(0 - P1);
                for (; i + 32 <= n; i += 32)
                {
                    v1 = Round(v1, BitConverter.ToUInt64(data, i));
                    v2 = Round(v2, BitConverter.ToUInt64(data, i + 8));
                    v3 = Round(v3, BitConverter.ToUInt64(data, i + 16));
                    v4 = Round(v4, BitConverter.ToUInt64(data, i + 24));
                }
                h = Rotl(v1, 1) + Rotl(v2, 7) + Rotl(v3, 12) + Rotl(v4, 18);
                h = Merge(Merge(Merge(Merge(h, v1), v2), v3), v4);
            }
            else
            {
                h = P5;
            }
            h += (ulong)n;
            for (; i + 8 <= n; i += 8)
                h = Rotl(h ^ Round(0, BitConverter.ToUInt64(data, i)), 27) * P1 + P4;
            if (i + 4 <= n)
            {
                h = Rotl(h ^ BitConverter.ToUInt32(data, i) * P1, 23) * P2 + P3;
                i += 4;
            }
            for (; i < n; i++)
                h = Rotl(h ^ data[i] * P5, 11) * P1;
            h ^= h >> 33;
            h *= P2;
            h ^= h >> 29;
            h *= P3;
            h ^= h >> 32;
            return h;
        }
    }
}
