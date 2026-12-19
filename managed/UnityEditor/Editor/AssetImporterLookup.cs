using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor.AssetImporters;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    [global::UnityEngine.@ExcludeFromObjectFactoryAttribute] public partial class AssetImporter
    {
        /// <summary>Strongly cached importers by normalized path (active or carrying unsaved edits,
        /// plus <c>null</c> negative entries for known-missing paths).</summary>
        static readonly Dictionary<string, AssetImporter> s_ByPath = new Dictionary<string, AssetImporter>(StringComparer.Ordinal);

        /// <summary>Clean built-in importers demoted to weak references after Play-mode startup so
        /// unreferenced startup importers and their YAML trees can be collected while preserving
        /// reference identity for live callers.</summary>
        static readonly Dictionary<string, WeakReference<AssetImporter>> s_WeakByPath = new Dictionary<string, WeakReference<AssetImporter>>(StringComparer.Ordinal);

        /// <summary>The importers importing their assets now, by path.</summary>
        static readonly Dictionary<string, AssetImporter> s_Importing = new Dictionary<string, AssetImporter>(StringComparer.Ordinal);

        /// <summary>True while any importer imports its asset.</summary>
        internal static bool AnyImporting => s_Importing.Count > 0;

        /// <summary>While the scope lasts, <see cref="GetAtPath"/> gives this importer for its asset:
        /// during an import the Editor gives the importing instance, afterwards another one with
        /// the .meta's settings (matches the Unity 6000.0.71f1 Editor, tests/projects/toolapis
        /// importer.during and importer.after).</summary>
        internal static ImportingScope Importing(string path, AssetImporter importer)
        {
            path = path.Replace('\\', '/');
            s_Importing.TryGetValue(path, out var outer);
            s_Importing[path] = importer;
            return new ImportingScope(path, outer);
        }

        internal readonly struct ImportingScope : IDisposable
        {
            readonly string m_Path;
            readonly AssetImporter m_Outer;

            internal ImportingScope(string path, AssetImporter outer)
            {
                m_Path = path;
                m_Outer = outer;
            }

            public void Dispose()
            {
                if (m_Outer != null) s_Importing[m_Path] = m_Outer;
                else s_Importing.Remove(m_Path);
            }
        }

        /// <summary>The importer of an asset, with its settings from the .meta (one instance per
        /// path, as in the Editor). Changes are saved into the .meta as the Editor saves them
        /// (ImporterMeta: SaveAndReimport, WriteImportSettingsIfDirty, an import's preprocessors).</summary>
        public static AssetImporter GetAtPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            path = path.Replace('\\', '/');
            if (s_Importing.TryGetValue(path, out var importing)) return importing;
            if (s_ByPath.TryGetValue(path, out var cached)) return cached;
            if (s_WeakByPath.TryGetValue(path, out var weak))
            {
                s_WeakByPath.Remove(path);
                if (weak.TryGetTarget(out var live))
                {
                    // Re-promote on explicit GetAtPath so subsequent edits (including userData on
                    // built-in importers that do not call SetDirty) stay strongly retained.
                    s_ByPath[path] = live;
                    return live;
                }
            }
            if (!Native.IsReady && string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return null;
            long traceStart = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            var guid = AssetDatabase.AssetPathToGUID(path);
            AssetImporter importer = null;
            if (!string.IsNullOrEmpty(guid))
            {
                try { importer = Create(path, guid); }
                catch (Exception e) { Debug.LogWarning($"Unbound: the importer of {path}: {e.Message}"); }
            }
            s_ByPath[path] = importer;
            if (traceStart != 0) Trace.Perf("AssetImporter.GetAtPath(miss)", traceStart);
            return importer;
        }

        internal static AssetImporter TryGetCached(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            path = path.Replace('\\', '/');
            if (s_Importing.TryGetValue(path, out var importing)) return importing;
            if (s_ByPath.TryGetValue(path, out var cached)) return cached;
            return s_WeakByPath.TryGetValue(path, out var weak) && weak.TryGetTarget(out var live) ? live : null;
        }

        internal static void Evict(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            var key = path.Replace('\\', '/');
            s_ByPath.Remove(key);
            s_WeakByPath.Remove(key);
        }

        internal static void RegisterForTest(string path, AssetImporter importer)
        {
            if (string.IsNullOrEmpty(path)) return;
            s_ByPath[path.Replace('\\', '/')] = importer;
        }

        /// <summary>Promotes a weak-cached importer back to a strong entry when it is mutated, so
        /// unsaved edits are never collected before being written or reimported.</summary>
        internal void PromoteCached()
        {
            if (string.IsNullOrEmpty(m_AssetPath)) return;
            var key = m_AssetPath.Replace('\\', '/');
            if (s_WeakByPath.TryGetValue(key, out var weak) && weak.TryGetTarget(out var live) && ReferenceEquals(live, this))
            {
                s_WeakByPath.Remove(key);
                s_ByPath[key] = this;
            }
        }

        /// <summary>Evaluates all active <see cref="PluginImporter.SetIncludeInBuildDelegate"/> callbacks
        /// registered during preprocess hooks and returns normalized asset paths excluded from the build.</summary>
        internal static List<string> CollectExcludedBuildPlugins()
        {
            var candidates = new List<PluginImporter>();
            foreach (var pair in s_ByPath)
            {
                if (pair.Value is PluginImporter pi && pi.HasIncludeInBuildDelegate)
                    candidates.Add(pi);
            }
            foreach (var pair in s_WeakByPath)
            {
                if (pair.Value.TryGetTarget(out var imp) && imp is PluginImporter pi && pi.HasIncludeInBuildDelegate)
                    candidates.Add(pi);
            }
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pi in candidates)
            {
                try
                {
                    if (!pi.EvaluateIncludeInBuildDelegate() && !string.IsNullOrEmpty(pi.assetPath))
                        excluded.Add(pi.assetPath.Replace('\\', '/'));
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: PluginImporter.SetIncludeInBuildDelegate for {pi.assetPath}: {e.Message}");
                }
            }
            var result = new List<string>(excluded);
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        /// <summary>The <c>userData</c>, <c>assetBundleName</c>, and <c>assetBundleVariant</c>
        /// values loaded from (or last saved to) the asset's .meta, used so unsaved or unwritten
        /// in-memory edits on built-in importers are preserved across weak-cache eviction.</summary>
        internal string m_LoadedUserData = "";
        internal string m_LoadedAssetBundleName = "";
        internal string m_LoadedAssetBundleVariant = "";

        /// <summary>Whether this importer holds unsaved or runtime-only edits that must stay pinned.</summary>
        internal virtual bool HasPendingInMemoryEdits =>
            m_SettingsChanged || m_UserDataChanged || m_BundleFieldsChanged
            || !string.Equals(m_UserData ?? "", m_LoadedUserData ?? "", StringComparison.Ordinal)
            || !string.Equals(m_AssetBundleName ?? "", m_LoadedAssetBundleName ?? "", StringComparison.Ordinal)
            || !string.Equals(m_AssetBundleVariant ?? "", m_LoadedAssetBundleVariant ?? "", StringComparison.Ordinal)
            || EditorUtility.IsDirty(this);

        /// <summary>Demotes clean, unmodified built-in importers from <see cref="s_ByPath"/> to
        /// <see cref="s_WeakByPath"/> and sweeps dead weak entries so startup-only importers and
        /// their YAML trees can be collected while preserving dirty/edited importers,
        /// <see cref="ScriptedImporter"/> subclasses, and reference identity for live handles.</summary>
        internal static int DemoteCleanCached()
        {
            int demoted = 0;
            if (s_WeakByPath.Count > 0)
            {
                List<string> dead = null;
                foreach (var pair in s_WeakByPath)
                {
                    if (!pair.Value.TryGetTarget(out _)) (dead ??= new List<string>()).Add(pair.Key);
                }
                if (dead != null)
                    foreach (var key in dead) s_WeakByPath.Remove(key);
            }
            if (s_ByPath.Count == 0) return 0;
            List<(string Key, AssetImporter Importer)> toDemote = null;
            foreach (var pair in s_ByPath)
            {
                var importer = pair.Value;
                if (importer is null) continue;
                if (s_Importing.ContainsKey(pair.Key)) continue;
                if (importer is AssetImporters.ScriptedImporter) continue;
                if (importer.HasPendingInMemoryEdits) continue;
                (toDemote ??= new List<(string, AssetImporter)>()).Add((pair.Key, importer));
            }
            if (toDemote != null)
            {
                foreach (var (key, importer) in toDemote)
                {
                    s_ByPath.Remove(key);
                    s_WeakByPath[key] = new WeakReference<AssetImporter>(importer);
                    demoted++;
                }
            }
            return demoted;
        }

        internal static void CacheForTests(string path, AssetImporter importer)
        {
            var key = path.Replace('\\', '/');
            s_WeakByPath.Remove(key);
            s_ByPath[key] = importer;
        }

        internal static bool IsStronglyCachedForTests(string path) =>
            s_ByPath.TryGetValue(path.Replace('\\', '/'), out var entry) && entry is not null;

        internal static void EvictDomainImporters(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            var remove = new List<string>();
            foreach (var pair in s_ByPath)
            {
                if (pair.Value is null) continue;
                if (GameDomain.BelongsTo(pair.Value.GetType(), oldContext)) remove.Add(pair.Key);
                else if (pair.Value is PluginImporter pi) pi.ClearDomainIncludeInBuildDelegate(oldContext);
            }
            foreach (var key in remove) s_ByPath.Remove(key);
            remove.Clear();
            foreach (var pair in s_WeakByPath)
            {
                if (!pair.Value.TryGetTarget(out var importer))
                {
                    remove.Add(pair.Key);
                    continue;
                }
                if (GameDomain.BelongsTo(importer.GetType(), oldContext)) remove.Add(pair.Key);
                else if (importer is PluginImporter pi) pi.ClearDomainIncludeInBuildDelegate(oldContext);
            }
            foreach (var key in remove) s_WeakByPath.Remove(key);
            remove.Clear();
            foreach (var pair in s_Importing)
            {
                if (pair.Value is null) continue;
                if (GameDomain.BelongsTo(pair.Value.GetType(), oldContext)) remove.Add(pair.Key);
                else if (pair.Value is PluginImporter pi) pi.ClearDomainIncludeInBuildDelegate(oldContext);
            }
            foreach (var key in remove) s_Importing.Remove(key);
        }

        /// <summary>Cached built-in engine importer types by YAML section name (engine assembly only).</summary>
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Type> s_BuiltinImporterTypes =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Type>(StringComparer.Ordinal);

        static Type ResolveBuiltinImporterType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return typeof(AssetImporter);
            return s_BuiltinImporterTypes.GetOrAdd(typeName, static name =>
            {
                var asm = typeof(AssetImporter).Assembly;
                var type = asm.GetType("UnityEditor." + name)
                    ?? asm.GetType("UnityEditor.AssetImporters." + name)
                    ?? asm.GetType("UnityEditor.U2D." + name)
                    ?? asm.GetType("UnityEditor.VFX." + name)
                    ?? asm.GetType("UnityEditorInternal." + name);
                return type != null && typeof(AssetImporter).IsAssignableFrom(type) && !type.IsAbstract
                    ? type
                    : typeof(AssetImporter);
            });
        }

        static AssetImporter Create(string path, string guid)
        {
            // A project settings file has no .meta: it is a native-format file of default settings
            // (tests/projects/defaultasset native.settings).
            if (SettingsAssets.AtPath(path) != null)
                return FromMeta(path, guid, "NativeFormatImporter", new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() }, cloneSettings: false);
            var settings = Native.LoadDocuments("meta:" + guid);
            if (settings.Count == 0) return null;
            var metaSection = settings[0].TypeName;
            var typeName = metaSection;
            // A ScriptedImporter that does not import the file: the extension's own importer is
            // the asset's (tests/projects/importselfload asset.Mismatch.json).
            if (typeName == "ScriptedImporter" && settings[0].Body.Ref("script") is var script
                && !ScriptedImports.ImportsAsset(script.Guid, script.FileId, path, AssetDatabaseRuntime.Info(guid).ImporterOverride))
            {
                // The extension's importer; an extension no importer knows is the DefaultImporter's
                // (asset.Override.ovr2: the Editor's AssetImporter).
                var own = AssetDatabase.ImporterOf(path);
                typeName = own == null || own == "ScriptedImporter" ? "DefaultImporter" : own;
            }
            else if (Compat.AssetPostprocessorParityMeasured && typeName == "TextScriptImporter"
                && AssetDatabase.ImporterOf(path) == "ShaderIncludeImporter")
            {
                typeName = "ShaderIncludeImporter";
            }
            var importer = FromMeta(path, guid, typeName, settings[0].Body, cloneSettings: false);
            if (importer != null && metaSection != typeName) importer.m_MetaSectionName = metaSection;
            return importer;
        }

        /// <summary>The importer a .meta's importer section (<paramref name="typeName"/>:
        /// <paramref name="body"/>) describes.</summary>
        internal static AssetImporter FromMeta(string path, string guid, string typeName, YNode body, bool cloneSettings = true)
        {
            AssetImporter importer;
            using (ObjectRegistry.AsAssets())
            {
                if (typeName == "ScriptedImporter")
                {
                    var script = body.Ref("script");
                    importer = ScriptedImports.CreateImporter(script.Guid, script.FileId, path, guid, body);
                }
                else
                {
                    var type = ResolveBuiltinImporterType(typeName);
                    importer = (AssetImporter)ObjectConstruction.CreateWithBacking(type);
                    importer.ReadExternalObjects(body);
                }
            }
            if (importer == null) return null;
            importer.m_Settings = cloneSettings ? MetaSettings.Clone(body) : body;
            importer.m_SettingsType = typeName;
            importer.m_ImportedSettings = null;
            importer.m_AssetPath = path;
            importer.m_Guid = guid;
            importer.userData = body.Str("userData");
            importer.m_LoadedUserData = importer.m_UserData ?? "";
            // As the .meta holds them, in lower case: reading writes nothing.
            importer.ReadBundle(body);
            importer.ReadSettings(body);
            importer.m_ImportedSettings ??= MetaSettings.ToJson(importer.m_Settings);
            importer.m_Loaded = true;
            EditorUtility.ClearDirty(importer);
            return importer;
        }

        /// <summary>Reads the importer's own settings from its section of the .meta.</summary>
        internal virtual void ReadSettings(YNode body) { }

        /// <summary>The settings as the .meta would hold them were nothing changed: without what the
        /// importer added itself on loading them (<see cref="TextureImporter"/>'s platforms).</summary>
        internal virtual YNode SavedSettings() => m_Settings;

        /// <summary>The settings a save writes: the importer's, but for what it reads differently
        /// from the file without a change since (<see cref="TextureImporter"/>'s version-1 sampler
        /// settings), which keeps the file's.</summary>
        internal virtual YNode WrittenSettings() => m_Settings;

        /// <summary>The settings were written into the .meta whole.</summary>
        internal virtual void SettingsWritten() { }

        /// <summary>The asset was imported again with this importer's settings.</summary>
        internal virtual void Reimported() { }

        /// <summary>The settings of the asset's .meta read into this importer again.</summary>
        internal void ReloadSettings()
        {
            if (string.IsNullOrEmpty(m_Guid)) return;
            var documents = Native.LoadDocuments("meta:" + m_Guid);
            if (documents.Count == 0) return;
            var body = documents[0].Body;
            m_Settings = body;
            m_ImportedSettings = null;
            m_UserData = body.Str("userData") ?? "";
            m_LoadedUserData = m_UserData;
            ReadBundle(body);
            ReadExternalObjects(body);
            ReadSettings(body);
            m_ImportedSettings ??= MetaSettings.ToJson(m_Settings);
            if (this is AssetImporters.ScriptedImporter)
                new YamlReader(new LoadedFile { Guid = m_Guid, Path = m_AssetPath }, metaNames: true).ReadScriptObject(this, body);
            ClearModifiedState();
        }

        /// <summary>Whether <see cref="AssetDatabase.WriteImportSettingsIfDirty"/> checks
        /// <see cref="EditorUtility.IsDirty"/> and <see cref="WriteCustomMeta"/>.</summary>
        internal virtual bool UsesDirtyFlagForWrite => false;

        /// <summary>Writes importer-specific sections into its `.meta` YAML map when the `.meta` is
        /// written for a change; returns true when it updated <paramref name="section"/>.</summary>
        internal virtual bool WriteCustomMeta(YText section) => false;

        /// <summary>Clears dirty and pending-write tracking after writing `.meta`.</summary>
        internal virtual void ClearModifiedState()
        {
            m_SettingsChanged = false;
            m_UserDataChanged = false;
            m_BundleFieldsChanged = false;
            m_LoadedUserData = m_UserData ?? "";
            m_LoadedAssetBundleName = m_AssetBundleName ?? "";
            m_LoadedAssetBundleVariant = m_AssetBundleVariant ?? "";
            EditorUtility.ClearDirty(this);
        }
    }

    /// <summary>A precompiled plugin's settings: on which platforms it is enabled, and with what. A
    /// plug-in whose .meta has none has those the Editor gives it by its kind and folders (Unbound's
    /// .meta reader fills them in; matches the Unity 6000.0.71f1 Editor, tests/projects/plugindefaults).</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] public sealed partial class PluginImporter : AssetImporter
    {
        sealed class Platform
        {
            internal bool Enabled;
            internal readonly Dictionary<string, string> Settings = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        readonly Dictionary<string, Platform> m_Platforms = new Dictionary<string, Platform>(StringComparer.OrdinalIgnoreCase);
        bool m_IsPreloaded;
        bool m_IsOverridable;
        bool m_IsExplicitlyReferenced;
        string[] m_DefineConstraints = Array.Empty<string>();
        bool m_InMemoryEdited;

        internal override bool HasPendingInMemoryEdits =>
            base.HasPendingInMemoryEdits || m_InMemoryEdited || m_IncludeInBuildDelegate != null;

        internal override bool UsesDirtyFlagForWrite => true;

        internal override void ClearModifiedState()
        {
            base.ClearModifiedState();
            m_InMemoryEdited = false;
        }

        void MarkInMemoryEdited()
        {
            m_InMemoryEdited = true;
            m_SettingsChanged = true;
            PromoteCached();
        }

        public PluginImporter() { }

        static readonly string[] s_PluginImporterKeyOrder =
        {
            "externalObjects",
            "serializedVersion",
            "iconMap",
            "executionOrder",
            "defineConstraints",
            "isPreloaded",
            "isOverridable",
            "isExplicitlyReferenced",
            "validateReferences",
            "platformData",
            "userData",
            "assetBundleName",
            "assetBundleVariant",
        };

        internal override void ReadSettings(YNode body)
        {
            m_Platforms.Clear();
            m_IsPreloaded = body.Bool("isPreloaded");
            m_IsOverridable = body.Bool("isOverridable");
            m_IsExplicitlyReferenced = body.Bool("isExplicitlyReferenced");
            var constraints = new List<string>();
            foreach (var item in body.Get("defineConstraints")?.Seq() ?? Array.Empty<YNode>()) constraints.Add(item.AsString());
            m_DefineConstraints = constraints.ToArray();
            var data = body.Get("platformData");
            if (data == null) return;
            if (data.Kind == YKind.Seq)
            {
                // - first: {Android: Android}  second: {enabled: 1, settings: {...}}
                ReadPairEntries(data.Items);
            }
            else if (data.Kind == YKind.Map)
            {
                // Modern layout (serializedVersion: 3): platformData: {Any: {enabled: 1, settings: {...}}, Editor: {...}}
                // Or legacy repeated `data:` map entries: platformData: {data: {first: {iPhone: iOS}, second: {...}}, ...}
                List<YNode> pairItems = null;
                for (int i = 0; i < data.Keys.Length; i++)
                {
                    if (data.Keys[i] == "data" && data.Values[i]?.Kind == YKind.Map && data.Values[i].Get("first") != null)
                        (pairItems ??= new List<YNode>()).Add(data.Values[i]);
                    else
                        Fill(data.Keys[i], data.Values[i]);
                }
                if (pairItems != null) ReadPairEntries(pairItems);
            }
        }

        void ReadPairEntries(IReadOnlyList<YNode> items)
        {
            // Unity serializedVersion 2 .meta files can hold both a legacy empty-group entry
            // (`- first: {'': Any}`) and a modern group-key entry (`- first: {Any: }`). Apply
            // legacy empty-group fallbacks first so exact group entries always take precedence.
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantExact = pass == 1;
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var first = item?.Get("first");
                    var second = item?.Get("second");
                    if (first == null || first.Kind != YKind.Map || first.Keys.Length == 0) continue;
                    var group = first.Keys[0];
                    bool isExact = !string.IsNullOrEmpty(group);
                    if (isExact != wantExact) continue;
                    var name = first.Values[0].AsString();
                    var platformName = !string.IsNullOrEmpty(name) ? name : group;
                    if (string.IsNullOrEmpty(platformName)) continue;
                    Fill(platformName, second, replace: isExact);
                }
            }
        }

        internal override bool WriteCustomMeta(YText section)
        {
            // Unity 6000.0 serializes PluginImporter.platformData as a sorted map (serializedVersion: 3).
            section.SetInOrder("serializedVersion", YText.Scalar("3"), s_PluginImporterKeyOrder);
            if (m_DefineConstraints == null || m_DefineConstraints.Length == 0)
            {
                section.SetInOrder("defineConstraints", YText.Seq(flow: true), s_PluginImporterKeyOrder);
            }
            else
            {
                var seq = YText.Seq(flow: false);
                foreach (var constraint in m_DefineConstraints)
                    seq.Items.Add(YText.Scalar(UnityYamlWriter.Scalar(constraint ?? "")));
                section.SetInOrder("defineConstraints", seq, s_PluginImporterKeyOrder);
            }
            section.SetInOrder("isPreloaded", YText.Scalar(m_IsPreloaded ? "1" : "0"), s_PluginImporterKeyOrder);
            section.SetInOrder("isOverridable", YText.Scalar(m_IsOverridable ? "1" : "0"), s_PluginImporterKeyOrder);
            section.SetInOrder("isExplicitlyReferenced", YText.Scalar(m_IsExplicitlyReferenced ? "1" : "0"), s_PluginImporterKeyOrder);
            if (m_Platforms.Count == 0)
            {
                section.SetInOrder("platformData", YText.Map(flow: true), s_PluginImporterKeyOrder);
            }
            else
            {
                var platformData = YText.Map(flow: false);
                var names = new List<string>(m_Platforms.Keys);
                names.Sort(StringComparer.Ordinal);
                foreach (var platformName in names)
                {
                    var platform = m_Platforms[platformName];
                    var entry = YText.Map(flow: false);
                    entry.Add("enabled", YText.Scalar(platform.Enabled ? "1" : "0"));
                    if (platform.Settings.Count == 0)
                    {
                        entry.Add("settings", YText.Map(flow: true));
                    }
                    else
                    {
                        var settings = YText.Map(flow: false);
                        var settingKeys = new List<string>(platform.Settings.Keys);
                        settingKeys.Sort(StringComparer.Ordinal);
                        foreach (var key in settingKeys)
                        {
                            var val = platform.Settings[key] ?? "";
                            settings.Add(ImporterMeta.QuoteYamlMapKey(key), YText.Scalar(val.Length == 0 ? "" : UnityYamlWriter.Scalar(val)));
                        }
                        entry.Add("settings", settings);
                    }
                    platformData.Add(ImporterMeta.QuoteYamlMapKey(platformName), entry);
                }
                section.SetInOrder("platformData", platformData, s_PluginImporterKeyOrder);
            }
            return true;
        }

        void Fill(string name, YNode entry, bool replace = false)
        {
            var platform = PlatformOf(name, create: true);
            if (replace) platform.Settings.Clear();
            if (entry == null) return;
            platform.Enabled = entry.Bool("enabled");
            var settings = entry.Get("settings");
            if (settings?.Kind != YKind.Map) return;
            for (int i = 0; i < settings.Keys.Length; i++) platform.Settings[settings.Keys[i]] = settings.Values[i].AsString();
        }

        Platform PlatformOf(string name, bool create)
        {
            if (m_Platforms.TryGetValue(name, out var platform) || !create) return platform;
            platform = new Platform();
            m_Platforms[name] = platform;
            return platform;
        }

        /// <summary>Unity's platform names for build targets (BuildPipeline.GetBuildTargetName).</summary>
        static string NameOf(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows => "Win",
            BuildTarget.StandaloneWindows64 => "Win64",
            BuildTarget.StandaloneOSX => "OSXUniversal",
            BuildTarget.StandaloneLinux64 => "Linux64",
            BuildTarget.iOS => "iOS",
            BuildTarget.Android => "Android",
            BuildTarget.WebGL => "WebGL",
            _ => target.ToString(),
        };

        /// <summary>Whether the platform's own setting enables the plug-in ("Any" and "Editor" included):
        /// "Any Platform" is not taken into account (tests/projects/plugindefaults `*.compatible`,
        /// `*.flags` editor).</summary>
        bool Enabled(string platformName) => PlatformOf(platformName, false)?.Enabled ?? false;

        public bool GetCompatibleWithAnyPlatform() => Enabled("Any");

        public void SetCompatibleWithAnyPlatform(bool enable) { PlatformOf("Any", true).Enabled = enable; MarkInMemoryEdited(); }

        /// <summary>The "Exclude &lt;platform&gt;" setting of "Any Platform", read as a .meta flag
        /// (1 or true; crates/unbound-project/src/plugins.rs `compatible_with` reads it so too).</summary>
        public bool GetExcludeFromAnyPlatform(string platformName) =>
            PlatformOf("Any", false)?.Settings.TryGetValue("Exclude " + platformName, out var v) == true && (v == "1" || v == "true");

        public bool GetExcludeFromAnyPlatform(BuildTarget platform) => GetExcludeFromAnyPlatform(NameOf(platform));

        public void SetExcludeFromAnyPlatform(string platformName, bool excludedFromAny) { PlatformOf("Any", true).Settings["Exclude " + platformName] = excludedFromAny ? "1" : "0"; MarkInMemoryEdited(); }

        public void SetExcludeFromAnyPlatform(BuildTarget platform, bool excludedFromAny) => SetExcludeFromAnyPlatform(NameOf(platform), excludedFromAny);

        public bool GetExcludeEditorFromAnyPlatform() => GetExcludeFromAnyPlatform("Editor");

        public void SetExcludeEditorFromAnyPlatform(bool excludedFromAny) => SetExcludeFromAnyPlatform("Editor", excludedFromAny);

        public bool GetCompatibleWithPlatform(string platformName) => Enabled(platformName);

        public bool GetCompatibleWithPlatform(BuildTarget platform) => GetCompatibleWithPlatform(NameOf(platform));

        public void SetCompatibleWithPlatform(string platformName, bool enable) { PlatformOf(platformName, true).Enabled = enable; MarkInMemoryEdited(); }

        public void SetCompatibleWithPlatform(BuildTarget platform, bool enable) => SetCompatibleWithPlatform(NameOf(platform), enable);

        public bool GetCompatibleWithEditor() => Enabled("Editor");

        public bool GetCompatibleWithEditor(string buildTarget) => GetCompatibleWithEditor();

        public bool GetCompatibleWithEditor(string buildTargetGroup, string buildTarget) => GetCompatibleWithEditor();

        public void SetCompatibleWithEditor(bool enable) => SetCompatibleWithPlatform("Editor", enable);

        /// <summary>A build target's setting; "Any" and "Editor" are no build targets and give ""
        /// (their settings are read with GetEditorData and GetExcludeFromAnyPlatform; tests/projects/plugindefaults
        /// `*.data`).</summary>
        public string GetPlatformData(string platformName, string key) =>
            platformName == "Any" || platformName == "Editor" ? "" : Setting(platformName, key);

        string Setting(string platformName, string key) =>
            PlatformOf(platformName, false)?.Settings.TryGetValue(key, out var v) == true ? v : "";

        public string GetPlatformData(BuildTarget platform, string key) => GetPlatformData(NameOf(platform), key);

        public void SetPlatformData(string platformName, string key, string value) { PlatformOf(platformName, true).Settings[key] = value; MarkInMemoryEdited(); }

        public void SetPlatformData(BuildTarget platform, string key, string value) => SetPlatformData(NameOf(platform), key, value);

        public string GetEditorData(string key) => Setting("Editor", key);

        public void SetEditorData(string key, string value) => SetPlatformData("Editor", key, value);

        public void ClearSettings() { m_Platforms.Clear(); MarkInMemoryEdited(); }

        /// <summary>A package's plug-in, which one of the same name in the project overrides (its
        /// .meta's setting; tests/projects/plugindefaults `*.flags` overridable).</summary>
        public bool GetIsOverridable() => m_IsOverridable;

        /// <summary>A delegate set with SetIncludeInBuildDelegate may leave the plugin out;
        /// otherwise it is included (its define constraints and platform settings are not checked
        /// yet).</summary>
        public bool ShouldIncludeInBuild()
        {
            if (m_IncludeInBuildDelegate != null && !m_IncludeInBuildDelegate(assetPath)) return false;
            Stubs.Ignored("PluginImporter.ShouldIncludeInBuild", "is not honoured yet: define constraints and platform settings are not checked");
            return true;
        }

        public bool isPreloaded
        {
            get { CheckImporterState("get_isPreloaded"); return m_IsPreloaded; }
            set { CheckImporterState("set_isPreloaded"); m_IsPreloaded = value; MarkInMemoryEdited(); }
        }

        public string[] DefineConstraints
        {
            get { CheckImporterState("get_DefineConstraints"); return m_DefineConstraints; }
            set { CheckImporterState("set_DefineConstraints"); m_DefineConstraints = value ?? Array.Empty<string>(); MarkInMemoryEdited(); }
        }

        /// <summary>Not a .NET assembly: a native library (.so, .a, .aar, a native .dll, ...).</summary>
        public bool isNativePlugin
        {
            get
            {
                if (!assetPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return true;
                try
                {
                    System.Reflection.AssemblyName.GetAssemblyName(Path.GetFullPath(assetPath));
                    return false;
                }
                catch (Exception)
                {
                    return true;
                }
            }
        }

        /// <summary>The extensions the PluginImporter imports (crates/unbound-project/src/plugin_defaults.rs
        /// PLUGIN_FILE_EXTENSIONS and FOLDER_PLUGIN_EXTENSIONS).</summary>
        static readonly string[] s_PluginExtensions =
        {
            ".dll", ".so", ".dylib", ".a", ".jar", ".aar", ".c", ".cc", ".cpp", ".h", ".m", ".mm", ".java", ".kt", ".swift", ".jslib", ".jspre",
            ".bundle", ".framework", ".xcframework", ".plugin", ".androidlib",
            // A Windows metadata file: its .meta names the PluginImporter (not measured).
            ".winmd",
        };

        static readonly HashSet<string> s_PluginExtensionSet = new HashSet<string>(s_PluginExtensions, StringComparer.OrdinalIgnoreCase);

        /// <summary>Whether the PluginImporter imports the file or folder at the path, by its extension.</summary>
        internal static bool IsPluginPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var ext = Path.GetExtension(path.AsSpan());
            return !ext.IsEmpty && s_PluginExtensionSet.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext);
        }

        public static PluginImporter[] GetAllImporters()
        {
            var importers = new List<PluginImporter>();
            foreach (var path in AssetDatabase.GetAllAssetPaths())
            {
                if (IsPluginPath(path) && GetAtPath(path) is PluginImporter importer) importers.Add(importer);
            }
            return importers.ToArray();
        }

        /// <summary>With "Any Platform" on, unless excluded from it; otherwise when enabled for it
        /// (tests/projects/plugindefaults `importers.*`; crates/unbound-project/src/plugins.rs
        /// `compatible_with` is the same rule).</summary>
        internal bool GetCompatibleWithPlatformOrAnyPlatformBuildTarget(string buildTarget) =>
            GetCompatibleWithAnyPlatform() ? !GetExcludeFromAnyPlatform(buildTarget) : Enabled(buildTarget);

        /// <summary>The plug-ins of a platform (Unity 6000.0): with an installed platform module's
        /// importer extension, of the plug-ins that go to one place in a build (the extension's final path) a package's
        /// overridable one is left out beside one of the project (tests/projects/plugindefaults
        /// `importers.Android`: a static library of one name in a package and in the project).</summary>
        public static PluginImporter[] GetImporters(string platformName)
        {
            var all = Array.FindAll(GetAllImporters(), i => i.GetCompatibleWithPlatformOrAnyPlatformBuildTarget(platformName));
            var finalPath = FinalPathRule(platformName);
            return finalPath == null ? all : LeaveOutOverridden(all, finalPath);
        }

        /// <summary>Unity's own loop (PluginImporter.GetImporters): of plug-ins with one final path
        /// the first stays, a later one that is not overridable takes an overridable one's place,
        /// a later overridable one is left out; a plug-in without a final path always stays.</summary>
        internal static PluginImporter[] LeaveOutOverridden(PluginImporter[] all, Func<PluginImporter, string> finalPath)
        {
            var importers = new List<PluginImporter>();
            var byFinalPath = new Dictionary<string, PluginImporter>(StringComparer.Ordinal);
            foreach (var importer in all)
            {
                var path = finalPath(importer);
                if (!string.IsNullOrEmpty(path))
                {
                    if (!byFinalPath.TryGetValue(path, out var first)) byFinalPath.Add(path, importer);
                    else if (first.GetIsOverridable() && !importer.GetIsOverridable())
                    {
                        byFinalPath[path] = importer;
                        importers.Remove(first);
                    }
                    else if (importer.GetIsOverridable()) continue;
                }
                importers.Add(importer);
            }
            return importers.ToArray();
        }

        /// <summary>Where a platform's importer extension puts a plug-in in a build (its final path),
        /// or null when the platform has none here: the Editor, a platform whose module is not
        /// installed (Unity's C# leaves out nothing without an extension), one Unbound does not know
        /// (tvOS, visionOS, Windows Store and others, whose modules may leave plug-ins out: Unbound
        /// leaves out nothing, unmeasured). The standalone players' rule is Unity's own C#
        /// (DesktopPluginImporterExtension); Android's is the base rule for a static library without
        /// a CPU (its file name; tests/projects/plugindefaults `importers.Android`). Where the rule is
        /// not known (Android's other plug-ins, which its module may place by kind, folder or CPU;
        /// iOS, WebGL) the plug-in is compared with no other, with a notice for an overridable one,
        /// which the platform's module might leave out.</summary>
        static Func<PluginImporter, string> FinalPathRule(string platformName)
        {
            BuildTarget target;
            switch (platformName)
            {
                case "Win": target = BuildTarget.StandaloneWindows; break;
                case "Win64": target = BuildTarget.StandaloneWindows64; break;
                case "OSXUniversal": target = BuildTarget.StandaloneOSX; break;
                case "Linux64": target = BuildTarget.StandaloneLinux64; break;
                case "Android": target = BuildTarget.Android; break;
                case "iOS": target = BuildTarget.iOS; break;
                case "WebGL": target = BuildTarget.WebGL; break;
                default: return null;
            }
            if (!BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Unknown, target)) return null;
            switch (target)
            {
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64:
                case BuildTarget.StandaloneOSX:
                case BuildTarget.StandaloneLinux64:
                    return importer => DesktopFinalPath(importer, platformName, target);
                case BuildTarget.Android:
                    return importer => AndroidFinalPath(importer, platformName);
                default:
                    return importer => UnknownFinalPath(importer, platformName);
            }
        }

        /// <summary>Android's final path where it is measured: a static library without a CPU by its
        /// file name (tests/projects/plugindefaults `importers.Android`); any other plug-in has none
        /// known.</summary>
        internal static string AndroidFinalPath(PluginImporter importer, string platformName) =>
            IsStaticLibrary(importer.assetPath) && string.IsNullOrEmpty(importer.GetPlatformData(platformName, "CPU"))
                ? Path.GetFileName(importer.assetPath)
                : UnknownFinalPath(importer, platformName);

        static string UnknownFinalPath(PluginImporter importer, string platformName)
        {
            if (importer.GetIsOverridable())
                Stubs.Ignored("PluginImporter.GetImporters(" + platformName + ")",
                    $"keeps {importer.assetPath}: whether the platform's module leaves out an overridable plug-in going to the same place in a build as another is not known");
            return "";
        }

        /// <summary>The base rule (DefaultPluginImporterExtension.CalculateFinalPluginPath): a CPU's
        /// folder, then the file name.</summary>
        static string BaseFinalPath(PluginImporter importer, string platformName)
        {
            var cpu = importer.GetPlatformData(platformName, "CPU");
            var name = Path.GetFileName(importer.assetPath);
            return !string.IsNullOrEmpty(cpu) && !string.Equals(cpu, "AnyCPU", StringComparison.OrdinalIgnoreCase) && !string.Equals(cpu, "None", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(cpu, name)
                : name;
        }

        static readonly System.Text.RegularExpressions.Regex s_LinuxLibrary =
            new System.Text.RegularExpressions.Regex(@"\.so(\.[0-9]+)*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        static bool IsStaticLibrary(string path) =>
            string.Equals(Path.GetExtension(path), ".a", StringComparison.OrdinalIgnoreCase);

        static bool IsCppSource(string path) =>
            Path.GetExtension(path).ToLowerInvariant() is ".cpp" or ".c" or ".h" or ".mm" or ".m";

        /// <summary>DesktopPluginImporterExtension.CalculateFinalPluginPath (Unity's own C#): "" for a
        /// native plug-in the player cannot use or a CPU of None; Windows by its CPU folder, macOS by
        /// the base rule, Linux by the file name.</summary>
        internal static string DesktopFinalPath(PluginImporter importer, string platformName, BuildTarget target)
        {
            var path = importer.assetPath;
            bool native = importer.isNativePlugin;
            var extension = Path.GetExtension(path).ToLowerInvariant();
            bool usable = target switch
            {
                BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => !native || extension == ".dll" || IsCppSource(path),
                BuildTarget.StandaloneOSX => !native || extension is ".bundle" or ".dylib" or ".xcprivacy" || s_LinuxLibrary.IsMatch(path) || IsCppSource(path),
                _ => !native || s_LinuxLibrary.IsMatch(path) || IsCppSource(path),
            };
            if (!usable) return "";
            var cpu = importer.GetPlatformData(platformName, "CPU");
            if (string.Equals(cpu, "None", StringComparison.OrdinalIgnoreCase)) return "";
            var name = Path.GetFileName(path);
            if (target == BuildTarget.StandaloneWindows || target == BuildTarget.StandaloneWindows64)
            {
                if (string.Equals(cpu, "ARM64", StringComparison.OrdinalIgnoreCase)) return Path.Combine(cpu, name);
                return Path.Combine(target == BuildTarget.StandaloneWindows ? "x86" : "x86_64", name);
            }
            return target == BuildTarget.StandaloneOSX ? BaseFinalPath(importer, platformName) : name;
        }

        public static PluginImporter[] GetImporters(BuildTarget platform) => GetImporters(NameOf(platform));

        /// <summary>With "Any Platform" on unless excluded, or enabled for the target; no plug-in is
        /// left out (Unity's own C#).</summary>
        public static PluginImporter[] GetImporters(string buildTargetGroup, string buildTarget) =>
            Array.FindAll(GetAllImporters(), i => i.GetCompatibleWithPlatformOrAnyPlatformBuildTarget(buildTarget));

        public static PluginImporter[] GetImporters(BuildTargetGroup buildTargetGroup, BuildTarget buildTarget) =>
            GetImporters(buildTargetGroup.ToString(), NameOf(buildTarget));
    }
}
