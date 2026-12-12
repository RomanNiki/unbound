using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor.Presets
{
    /// <summary>
    /// The type of object a preset applies to: a native class by its id, a script's class by its
    /// script (Unity's PresetType, whose fields and equality its published C# gives). Matches the
    /// Unity 6000.0.71f1 Editor (tests/projects/presets type.*, tests/projects/editortitlebar
    /// presetValid): an object of a class excluded from presets
    /// (<see cref="ExcludeFromPresetAttribute"/>: GameObject, Texture2D, Preset) is no valid type;
    /// a component, a script's object (MonoBehaviour, ScriptableObject) or an importer is a valid
    /// default type, another asset (a Material, an AnimationClip) a valid type that has no default
    /// presets.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public partial struct PresetType : IEquatable<PresetType>
    {
        int m_NativeTypeID;
        MonoScript m_ManagedTypePPtr;
        string m_ManagedTypeFallback;

        public PresetType(Object o)
        {
            m_NativeTypeID = 0;
            m_ManagedTypePPtr = null;
            m_ManagedTypeFallback = string.Empty;
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.PresetType.ctor"); return; }
            if (!o) throw ObjectErrors.Argument(o, "target");
            var type = o.GetType();
            if (o is MonoBehaviour || o is ScriptableObject)
            {
                m_NativeTypeID = ScriptClassId;
                m_ManagedTypePPtr = MonoScript.FromType(type);
                if (m_ManagedTypePPtr == null) m_ManagedTypeFallback = type.FullName ?? string.Empty;
            }
            else if (o is UnityEditor.AssetImporters.ScriptedImporter)
            {
                m_NativeTypeID = ScriptedImporterClassId;
                m_ManagedTypePPtr = MonoScript.FromType(type);
                if (m_ManagedTypePPtr == null) m_ManagedTypeFallback = type.FullName ?? string.Empty;
            }
            else
            {
                m_NativeTypeID = NativeClassIdOf(type);
            }
        }

        internal PresetType(int nativeTypeID, MonoScript script, string fallback)
        {
            m_NativeTypeID = nativeTypeID;
            m_ManagedTypePPtr = script;
            m_ManagedTypeFallback = fallback ?? string.Empty;
        }

        /// <summary>The class id a script's object is stored under (MonoBehaviour's, a ScriptableObject's
        /// too: tests/projects/presets Tuned.preset m_TargetType).</summary>
        const int ScriptClassId = 114;
        /// <summary>The class id a ScriptedImporter subclass is stored under (unity-6000.0.71f1.jsonl).</summary>
        const int ScriptedImporterClassId = 2089858483;

        /// <summary>The class the type names (null: none Unbound knows).</summary>
        Type TargetType =>
            m_ManagedTypePPtr != null ? m_ManagedTypePPtr.GetClass()
            : !string.IsNullOrEmpty(m_ManagedTypeFallback) ? ResolveManagedType(m_ManagedTypeFallback)
            : m_NativeTypeID == 0 ? typeof(Object) : NativeTypeOf(m_NativeTypeID);

        public bool IsValid()
        {
            if ((m_NativeTypeID == ScriptClassId || m_NativeTypeID == ScriptedImporterClassId)
                && m_ManagedTypePPtr == null && string.IsNullOrEmpty(m_ManagedTypeFallback))
                return false;
            var type = TargetType;
            return m_NativeTypeID != 0 && type != null && type != typeof(Preset)
                && !type.IsDefined(typeof(ExcludeFromPresetAttribute), false);
        }

        public bool IsValidDefault()
        {
            if (!IsValid()) return false;
            var type = TargetType;
            return typeof(Component).IsAssignableFrom(type) || typeof(AssetImporter).IsAssignableFrom(type)
                || typeof(ScriptableObject).IsAssignableFrom(type);
        }

        public string GetManagedTypeName()
        {
            if (m_ManagedTypePPtr != null) return m_ManagedTypePPtr.GetClass()?.FullName ?? m_ManagedTypePPtr.name;
            if (!string.IsNullOrEmpty(m_ManagedTypeFallback)) return m_ManagedTypeFallback;
            return TargetType?.FullName ?? string.Empty;
        }

        public override bool Equals(object obj) => obj is PresetType other && Equals(other);

        public bool Equals(PresetType other) =>
            m_NativeTypeID == other.m_NativeTypeID && m_ManagedTypePPtr == other.m_ManagedTypePPtr
            && m_ManagedTypeFallback == other.m_ManagedTypeFallback;

        public override int GetHashCode() => HashCode.Combine(m_NativeTypeID, m_ManagedTypePPtr == null ? 0 : m_ManagedTypePPtr.GetInstanceID(), m_ManagedTypeFallback);

        public static bool operator ==(PresetType a, PresetType b) => a.Equals(b);

        public static bool operator !=(PresetType a, PresetType b) => !a.Equals(b);

        /// <summary>A type as a preset or the PresetManager stores it (m_NativeTypeID,
        /// m_ManagedTypePPtr, m_ManagedTypeFallback).</summary>
        internal static PresetType Read(YNode node, IReferenceResolver resolver)
        {
            if (node == null) return default;
            var script = node.Ref("m_ManagedTypePPtr");
            return new PresetType(node.Int("m_NativeTypeID"),
                script.IsNull || resolver == null ? null : resolver.Resolve(script, typeof(MonoScript)) as MonoScript,
                node.Str("m_ManagedTypeFallback"));
        }

        static string s_NativeTableVersion;
        static Dictionary<string, int> s_NativeIdByName;
        static Dictionary<int, Type> s_NativeTypeById;

        static void EnsureNativeTable()
        {
            var version = ProjectInfo.UnityVersion;
            if (s_NativeIdByName != null && s_NativeTableVersion == version) return;
            var byName = new Dictionary<string, int>(StringComparer.Ordinal);
            var byId = new Dictionary<int, Type>();
            var table = ClassCoverage.UnityTable(version);
            if (table != null)
            {
                var assemblyTypes = new Dictionary<string, Type>(StringComparer.Ordinal);
                foreach (var asm in new[] { typeof(Object).Assembly, typeof(Preset).Assembly })
                    foreach (var t in asm.GetTypes())
                        if (typeof(Object).IsAssignableFrom(t) && !assemblyTypes.ContainsKey(t.Name))
                            assemblyTypes[t.Name] = t;
                foreach (var pair in table)
                {
                    if (!byName.ContainsKey(pair.Value.Name)) byName[pair.Value.Name] = pair.Key;
                    if (assemblyTypes.TryGetValue(pair.Value.Name, out var managed)) byId[pair.Key] = managed;
                }
            }
            s_NativeTableVersion = version;
            s_NativeIdByName = byName;
            s_NativeTypeById = byId;
        }

        static int NativeClassIdOf(Type type)
        {
            int id = ClassIds.IdOf(type);
            if (id > 0) return id;
            EnsureNativeTable();
            return s_NativeIdByName.TryGetValue(type.Name, out id) ? id : 0;
        }

        static Type NativeTypeOf(int classId)
        {
            var type = EngineTypes.ForClassId(classId, null, warn: false);
            if (type != null) return type;
            EnsureNativeTable();
            return s_NativeTypeById.TryGetValue(classId, out type) ? type : null;
        }

        static Type ResolveManagedType(string fullName)
        {
            if (EditorHooks.FindEngineOrEditorType(fullName) is Type builtIn) return builtIn;
            foreach (var assembly in GameDomain.Assemblies())
                if (assembly.GetType(fullName) is Type active) return active;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (!GameDomain.IsStaleCollectible(assembly) && assembly.GetType(fullName) is Type found) return found;
            return null;
        }
    }

    /// <summary>A default preset of the Preset Manager: its filter, preset and whether it applies
    /// (Unity's DefaultPreset, as its published C# declares it; a default one is enabled).</summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public partial struct DefaultPreset
    {
        [SerializeField]
        [Obsolete("Use the new getter/setter instead. (UnityUpgradable) -> filter")]
        public string m_Filter;
        [SerializeField]
        [Obsolete("Use the new getter/setter instead. (UnityUpgradable) -> preset")]
        public Preset m_Preset;
        [SerializeField]
        bool m_Disabled;

#pragma warning disable 618
        public string filter { get => m_Filter; set => m_Filter = value; }
        public Preset preset { get => m_Preset; set => m_Preset = value; }
#pragma warning restore 618
        public bool enabled { get => !m_Disabled; set => m_Disabled = !value; }

        public DefaultPreset(string filter, Preset preset) : this(filter, preset, true) { }

        public DefaultPreset(string filter, Preset preset, bool enabled)
        {
#pragma warning disable 618
            m_Filter = filter;
            m_Preset = preset;
#pragma warning restore 618
            m_Disabled = !enabled;
        }
    }

    /// <summary>
    /// A preset asset: the type it applies to and the property values it holds (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/presets asset.*, made.*, apply.*). Its default presets are
    /// the Preset Manager's (ProjectSettings/PresetManager.asset):
    /// <see cref="GetDefaultPresetsForObject"/>. Creating and applying presets read and write through
    /// <see cref="SerializedObject"/>; types whose properties Unbound's SerializedObject does not
    /// cover cannot apply those unmapped properties.
    /// </summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute]
    [ClassId(181963792)]
    public sealed partial class Preset : Object
    {
        static readonly HashSet<string> s_SkippedRoots = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset",
            "m_GameObject", "m_Name", "m_Script", "m_Children", "m_Father",
        };

        /// <summary>Importer internal metadata roots excluded from Unity's preset serialization
        /// (matches Unity 6000.0.71f1 Editor-authored TexBase.preset).</summary>
        static readonly HashSet<string> s_SkippedImporterRoots = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_InternalIDToNameTable", "m_UsedFileIDs", "m_Output",
        };

        PresetType m_TargetType;
        PropertyModification[] m_Properties = Array.Empty<PropertyModification>();
        string[] m_ExcludedProperties = Array.Empty<string>();
        bool m_IsCoupled;

        internal Preset() { }

        public Preset(Object source)
        {
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.Preset.ctor"); return; }
            if (!source) throw ObjectErrors.Argument(source, "source");
            var type = new PresetType(source);
            if (!type.IsValid()) throw new NotSupportedException($"Preset cannot be created from {source.GetType().FullName}.");
            m_TargetType = type;
            m_Properties = CaptureProperties(source);
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Name = body.Str("m_Name");
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.Preset (asset load)"); return; }
            m_TargetType = PresetType.Read(body.Get("m_TargetType"), resolver);
            var properties = new List<PropertyModification>();
            foreach (var p in body.Get("m_Properties")?.Seq() ?? Array.Empty<YNode>())
            {
                var reference = p.Ref("objectReference");
                properties.Add(new PropertyModification
                {
                    target = null,
                    propertyPath = p.Str("propertyPath"),
                    value = p.Str("value"),
                    objectReference = reference.IsNull || resolver == null ? null : resolver.Resolve(reference, typeof(Object)),
                });
            }
            m_Properties = properties.ToArray();
            var excluded = new List<string>();
            foreach (var e in body.Get("m_ExcludedProperties")?.Seq() ?? Array.Empty<YNode>()) excluded.Add(e.AsString());
            m_ExcludedProperties = excluded.ToArray();
            var coupled = body.Get("m_CoupledType");
            bool hasCoupledProps = false;
            foreach (var _ in body.Get("m_CoupledProperties")?.Seq() ?? Array.Empty<YNode>()) { hasCoupledProps = true; break; }
            m_IsCoupled = (coupled != null && coupled.Int("m_NativeTypeID") != 0) || hasCoupledProps;
            if (m_IsCoupled) Stubs.NotImplemented("UnityEditor.Presets.Preset (coupled presets)");
        }

        public PropertyModification[] PropertyModifications
        {
            get
            {
                var copy = new PropertyModification[m_Properties.Length];
                for (int i = 0; i < copy.Length; i++)
                {
                    var p = m_Properties[i];
                    copy[i] = new PropertyModification { target = p.target, propertyPath = p.propertyPath, value = p.value, objectReference = p.objectReference };
                }
                return copy;
            }
        }

        public string[] excludedProperties
        {
            get => (string[])m_ExcludedProperties.Clone();
            set => m_ExcludedProperties = value == null ? Array.Empty<string>() : (string[])value.Clone();
        }

        public bool ApplyTo(Object target) => ApplyTo(target, Array.Empty<string>());

        public bool ApplyTo(Object target, string[] selectedPropertyPaths)
        {
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.Preset.ApplyTo"); return false; }
            if (!target) throw ObjectErrors.Argument(target, "target");
            if (!CanBeAppliedTo(target)) return false;
            if (!IsMeasuredPropertyTarget(target))
                Stubs.NotImplemented($"UnityEditor.Presets.Preset.ApplyTo (serialized properties of {TargetKindLabel(target)})");
            using var so = new SerializedObject(target);
            bool filterSelected = selectedPropertyPaths != null && selectedPropertyPaths.Length > 0;
            bool anyWritten = false;
            int skipped = 0;
            string pendingUserData = null, pendingBundleName = null, pendingBundleVariant = null;
            foreach (var m in m_Properties)
            {
                if (m == null || string.IsNullOrEmpty(m.propertyPath)) continue;
                if (IsExcluded(m.propertyPath)) continue;
                if (filterSelected && !MatchesAny(m.propertyPath, selectedPropertyPaths)) continue;
                if (TryApplyImporterCommon(target, m, ref pendingUserData, ref pendingBundleName, ref pendingBundleVariant)) continue;
                if (ApplyModification(so, m))
                {
                    anyWritten = true;
                    if (target is AssetImporter)
                        CaptureImporterCommon(m, ref pendingUserData, ref pendingBundleName, ref pendingBundleVariant);
                }
                else if (!IsDefaultUnmappedMaterialVariantField(target, m))
                    skipped++;
            }
            if (skipped > 0)
                Stubs.Ignored($"UnityEditor.Presets.Preset.ApplyTo ({target.GetType().FullName})", $"skipped {skipped} serialized properties not mapped in SerializedObject yet");
            if (anyWritten) so.ApplyModifiedPropertiesWithoutUndo();
            if (target is AssetImporter importer)
                SyncImporterCommon(importer, pendingUserData, pendingBundleName, pendingBundleVariant);
            return true;
        }

        static bool TryApplyImporterCommon(Object target, PropertyModification m,
            ref string userData, ref string bundleName, ref string bundleVariant)
        {
            if (target is not AssetImporter importer) return false;
            if (m.propertyPath == "m_ExternalObjects.Array.size"
                && (string.IsNullOrEmpty(m.value) || m.value == "0")
                && importer.GetExternalObjectMap().Count == 0)
                return true;
            if (target is not UnityEditor.AssetImporters.ScriptedImporter) return false;
            return CaptureImporterCommon(m, ref userData, ref bundleName, ref bundleVariant);
        }

        static bool CaptureImporterCommon(PropertyModification m,
            ref string userData, ref string bundleName, ref string bundleVariant)
        {
            switch (m.propertyPath)
            {
                case "m_UserData": userData = m.value ?? ""; return true;
                case "m_AssetBundleName": bundleName = m.value ?? ""; return true;
                case "m_AssetBundleVariant": bundleVariant = m.value ?? ""; return true;
                default: return false;
            }
        }

        static void SyncImporterCommon(AssetImporter importer, string userData, string bundleName, string bundleVariant)
        {
            if (userData != null && importer.userData != userData)
            {
                importer.userData = userData;
                importer.Changed();
            }
            string nextName = bundleName ?? importer.assetBundleName;
            string nextVariant = bundleVariant ?? importer.assetBundleVariant;
            importer.SetBundleFields(nextName, nextVariant);
        }

        static bool IsDefaultUnmappedMaterialVariantField(Object target, PropertyModification m) =>
            target is Material && ((m.propertyPath == "m_Parent" && m.objectReference == null)
                || (m.propertyPath == "m_ModifiedSerializedProperties" && (string.IsNullOrEmpty(m.value) || m.value == "0")));

        public bool DataEquals(Object target)
        {
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.Preset.DataEquals"); return false; }
            if (!target) throw ObjectErrors.Argument(target, "target");
            if (!CanBeAppliedTo(target)) return false;
            var actual = CaptureProperties(target);
            var expected = new Dictionary<string, PropertyModification>(StringComparer.Ordinal);
            foreach (var m in m_Properties)
                if (m != null && !string.IsNullOrEmpty(m.propertyPath) && !IsExcluded(m.propertyPath)
                    && !IsDefaultUnmappedMaterialVariantField(target, m))
                    expected[m.propertyPath] = m;
            var current = new Dictionary<string, PropertyModification>(StringComparer.Ordinal);
            foreach (var m in actual)
                if (m != null && !string.IsNullOrEmpty(m.propertyPath) && !IsExcluded(m.propertyPath))
                    current[m.propertyPath] = m;
            if (expected.Count != current.Count) return false;
            foreach (var pair in expected)
            {
                if (!current.TryGetValue(pair.Key, out var other)) return false;
                if ((pair.Value.value ?? "") != (other.value ?? "") || pair.Value.objectReference != other.objectReference)
                    return false;
            }
            return true;
        }

        public bool UpdateProperties(Object source)
        {
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.Preset.UpdateProperties"); return false; }
            if (!source) throw ObjectErrors.Argument(source, "source");
            if (!CanBeAppliedTo(source)) return false;
            m_Properties = CaptureProperties(source);
            return true;
        }

        public PresetType GetPresetType() => m_TargetType;

        // As Unity's published C# for Preset computes them.
        public string GetTargetFullTypeName() => GetPresetType().GetManagedTypeName();

        public string GetTargetTypeName()
        {
            string full = GetTargetFullTypeName();
            int lastDot = full.LastIndexOf(".", StringComparison.Ordinal);
            if (lastDot == -1) lastDot = full.LastIndexOf(":", StringComparison.Ordinal);
            return lastDot != -1 ? full.Substring(lastDot + 1) : full;
        }

        public bool IsValid() => m_TargetType.IsValid();

        internal bool IsCoupled() => m_IsCoupled;

        public bool CanBeAppliedTo(Object target) => target != null && IsValid() && new PresetType(target) == m_TargetType;

        [Unbound.Stub]
        internal Object GetReferenceObject()
        {
            Stubs.NotImplemented("UnityEditor.Presets.Preset.GetReferenceObject");
            return null;
        }

        /// <summary>The Preset Manager's enabled presets for the target's type whose filter takes it,
        /// in their order (tests/projects/presets defaults.*).</summary>
        public static Preset[] GetDefaultPresetsForObject(Object target)
        {
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.Preset.GetDefaultPresetsForObject"); return Array.Empty<Preset>(); }
            if (!target) throw ObjectErrors.Argument(target, "target");
            var type = new PresetType(target);
            var found = new List<Preset>();
            foreach (var d in GetDefaultPresetsForType(type))
                if (d.enabled && d.preset != null && d.preset.IsValid() && FilterTakes(d.filter, target)) found.Add(d.preset);
            return found.ToArray();
        }

        [Obsolete("Use GetDefaultPresetsForObject to get the full ordered list of default Presets that would be applied to that Object")]
        public static Preset GetDefaultForObject(Object target)
        {
            var defaults = GetDefaultPresetsForObject(target);
            return defaults.Length > 0 ? defaults[0] : null;
        }

        [Obsolete("Use GetDefaultPresetsForType to get the full list of default Presets for a given PresetType.")]
        public static Preset GetDefaultForPreset(Preset preset)
        {
            if (preset == null) throw new ArgumentNullException(nameof(preset));
            foreach (var d in GetDefaultPresetsForType(preset.GetPresetType()))
                if (d.filter == string.Empty) return d.preset;
            return null;
        }

        public static PresetType[] GetAllDefaultTypes()
        {
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.Preset.GetAllDefaultTypes"); return Array.Empty<PresetType>(); }
            var types = new List<PresetType>();
            foreach (var (type, presets) in ManagerDefaults())
                if (presets.Count > 0) types.Add(type);
            return types.ToArray();
        }

        /// <summary>The Preset Manager's entries for <paramref name="type"/>, disabled ones too, in
        /// its order (tests/projects/presets defaultsForType.*).</summary>
        public static DefaultPreset[] GetDefaultPresetsForType(PresetType type)
        {
            if (!Compat.EditorTitlebarMeasured) { Stubs.NotImplemented("UnityEditor.Presets.Preset.GetDefaultPresetsForType"); return Array.Empty<DefaultPreset>(); }
            foreach (var (listed, presets) in ManagerDefaults())
                if (listed == type) return presets.ToArray();
            return Array.Empty<DefaultPreset>();
        }

        [Unbound.Stub]
        public static bool SetDefaultPresetsForType(PresetType type, DefaultPreset[] presets)
        {
            Stubs.NotImplemented("UnityEditor.Presets.Preset.SetDefaultPresetsForType");
            return false;
        }

        [Obsolete("Use SetDefaultPresetsForType instead.")]
        public static bool SetAsDefault(Preset preset)
        {
            if (preset == null) throw new ArgumentNullException(nameof(preset));
            return SetDefaultPresetsForType(preset.GetPresetType(), new[] { new DefaultPreset(string.Empty, preset) });
        }

        public static void RemoveFromDefault(Preset preset)
        {
            var type = preset.GetPresetType();
            var list = GetDefaultPresetsForType(type);
            var kept = new List<DefaultPreset>();
            foreach (var d in list) if (d.preset != preset) kept.Add(d);
            if (kept.Count != list.Length) SetDefaultPresetsForType(type, kept.ToArray());
        }

        [Obsolete("Use PresetType.IsValidDefault instead.")]
        public static bool IsPresetExcludedFromDefaultPresets(Preset preset)
        {
            if (preset == null) throw new ArgumentNullException(nameof(preset));
            return !preset.GetPresetType().IsValidDefault();
        }

        [Obsolete("Use PresetType.IsValidDefault instead.")]
        public static bool IsObjectExcludedFromDefaultPresets(Object target) => !new PresetType(target).IsValidDefault();

        [Obsolete("Use PresetType.IsValid instead.")]
        public static bool IsObjectExcludedFromPresets(Object target) => !new PresetType(target).IsValid();

        // As Unity's published C# for Preset decides it.
        public static bool IsEditorTargetAPreset(Object target) =>
            target is Component comp ? ((int)comp.gameObject.hideFlags == 93) : !AssetDatabase.Contains(target);

        bool IsExcluded(string path) => m_ExcludedProperties.Length > 0 && MatchesAny(path, m_ExcludedProperties);

        static bool MatchesAny(string path, string[] prefixes)
        {
            foreach (var prefix in prefixes)
                if (!string.IsNullOrEmpty(prefix) && PrefabValues.Within(path, prefix)) return true;
            return false;
        }

        static bool IsMeasuredPropertyTarget(Object target)
        {
            if (SerializedTree.HasScriptFields(target)) return true;
            var type = target.GetType();
            if (type == typeof(Transform) || type == typeof(BoxCollider)) return true;
            if (type == typeof(TextureImporter) && TypeTreeTargets.Of(target) != null) return true;
            return target is Material material && type == typeof(Material) && !material.isVariant;
        }

        static string TargetKindLabel(Object target) =>
            target is Material material && material.isVariant
                ? "UnityEngine.Material (variant)"
                : target.GetType().FullName;

        /// <summary>Reads an object's serialized leaf properties through SerializedObject, omitting
        /// identity and hierarchy headers (tests/projects/presets made.*).</summary>
        static PropertyModification[] CaptureProperties(Object source)
        {
            var sourceType = source.GetType();
            if (!IsMeasuredPropertyTarget(source))
                Stubs.NotImplemented($"UnityEditor.Presets.Preset (serialized properties of {TargetKindLabel(source)})");
            var list = new List<PropertyModification>();
            if (source is UnityEditor.AssetImporters.ScriptedImporter scripted)
            {
                int externalCount = scripted.GetExternalObjectMap().Count;
                if (externalCount > 0)
                    Stubs.NotImplemented("UnityEditor.Presets.Preset (non-empty m_ExternalObjects on ScriptedImporter)");
                list.Add(new PropertyModification { target = null, propertyPath = "m_ExternalObjects.Array.size", value = externalCount.ToString(CultureInfo.InvariantCulture), objectReference = null });
                list.Add(new PropertyModification { target = null, propertyPath = "m_UserData", value = scripted.userData ?? "", objectReference = null });
                list.Add(new PropertyModification { target = null, propertyPath = "m_AssetBundleName", value = scripted.assetBundleName ?? "", objectReference = null });
                list.Add(new PropertyModification { target = null, propertyPath = "m_AssetBundleVariant", value = scripted.assetBundleVariant ?? "", objectReference = null });
            }
            bool isImporter = source is AssetImporter;
            using var so = new SerializedObject(source);
            var it = so.GetIterator();
            bool enter = true;
            while (it.Next(enter))
            {
                if (it.depth == 0 && (s_SkippedRoots.Contains(it.name) || (isImporter && s_SkippedImporterRoots.Contains(it.name))))
                {
                    enter = false;
                    continue;
                }
                if (it.propertyType == SerializedPropertyType.String)
                {
                    list.Add(new PropertyModification { target = null, propertyPath = it.propertyPath, value = it.stringValue ?? "", objectReference = null });
                    enter = false;
                    continue;
                }
                if (it.propertyType == SerializedPropertyType.ObjectReference)
                {
                    list.Add(new PropertyModification { target = null, propertyPath = it.propertyPath, value = "", objectReference = it.objectReferenceValue });
                    enter = false;
                    continue;
                }
                if (it.propertyType == SerializedPropertyType.ArraySize)
                {
                    list.Add(new PropertyModification { target = null, propertyPath = it.propertyPath, value = it.intValue.ToString(CultureInfo.InvariantCulture), objectReference = null });
                    enter = false;
                    continue;
                }
                if (it.propertyType == SerializedPropertyType.ManagedReference
                    || it.propertyType == SerializedPropertyType.AnimationCurve
                    || it.propertyType == SerializedPropertyType.Gradient)
                {
                    Stubs.NotImplemented($"UnityEditor.Presets.Preset (property type {it.propertyType} on {sourceType.FullName}.{it.propertyPath})");
                    enter = false;
                    continue;
                }
                if (it.hasChildren)
                {
                    enter = true;
                    continue;
                }
                enter = false;
                string value;
                switch (it.propertyType)
                {
                    case SerializedPropertyType.Boolean:
                        value = it.boolValue ? "1" : "0";
                        break;
                    case SerializedPropertyType.Float:
                        value = it.numericType == SerializedPropertyNumericType.Double
                            ? FloatText.Format(it.doubleValue)
                            : FloatText.Format(it.floatValue);
                        break;
                    case SerializedPropertyType.Integer:
                    case SerializedPropertyType.Enum:
                    case SerializedPropertyType.LayerMask:
                    case SerializedPropertyType.Character:
                        value = it.numericType == SerializedPropertyNumericType.UInt64
                            ? it.ulongValue.ToString(CultureInfo.InvariantCulture)
                            : it.numericType == SerializedPropertyNumericType.UInt32
                                ? it.uintValue.ToString(CultureInfo.InvariantCulture)
                                : it.longValue.ToString(CultureInfo.InvariantCulture);
                        break;
                    default:
                        Stubs.NotImplemented($"UnityEditor.Presets.Preset (property type {it.propertyType} on {sourceType.FullName}.{it.propertyPath})");
                        continue;
                }
                list.Add(new PropertyModification { target = null, propertyPath = it.propertyPath, value = value, objectReference = null });
            }
            return list.ToArray();
        }

        static bool ApplyModification(SerializedObject so, PropertyModification m)
        {
            const string arraySizeSuffix = ".Array.size";
            if (m.propertyPath.EndsWith(arraySizeSuffix, StringComparison.Ordinal))
            {
                var arrayPath = m.propertyPath.Substring(0, m.propertyPath.Length - arraySizeSuffix.Length);
                var arrayProp = so.FindProperty(arrayPath);
                if (arrayProp == null || !int.TryParse(m.value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int size) || size < 0)
                    return false;
                arrayProp.arraySize = size;
                return true;
            }
            var prop = so.FindProperty(m.propertyPath);
            if (prop == null) return false;
            switch (prop.propertyType)
            {
                case SerializedPropertyType.Boolean:
                    prop.boolValue = m.value == "1" || string.Equals(m.value, "true", StringComparison.OrdinalIgnoreCase);
                    return true;
                case SerializedPropertyType.Float:
                    if (prop.numericType == SerializedPropertyNumericType.Double)
                    {
                        if (!double.TryParse(m.value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return false;
                        prop.doubleValue = d;
                    }
                    else
                    {
                        if (!float.TryParse(m.value, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) return false;
                        prop.floatValue = f;
                    }
                    return true;
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.Character:
                    if (prop.numericType == SerializedPropertyNumericType.UInt64)
                    {
                        if (!ulong.TryParse(m.value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ul)) return false;
                        prop.ulongValue = ul;
                    }
                    else if (prop.numericType == SerializedPropertyNumericType.UInt32)
                    {
                        if (!uint.TryParse(m.value, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint ui)) return false;
                        prop.uintValue = ui;
                    }
                    else
                    {
                        if (!long.TryParse(m.value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return false;
                        prop.longValue = l;
                    }
                    return true;
                case SerializedPropertyType.String:
                    prop.stringValue = m.value ?? "";
                    return true;
                case SerializedPropertyType.ObjectReference:
                    prop.objectReferenceValue = m.objectReference;
                    return true;
                default:
                    return false;
            }
        }

        static List<(PresetType Type, List<DefaultPreset> Presets)> s_TestDefaults;

        /// <summary>Overrides the Preset Manager's defaults for managed unit tests (which have no
        /// native asset database to resolve .preset GUIDs); disposing restores previous state.</summary>
        internal static IDisposable DefaultsForTests(List<(PresetType Type, List<DefaultPreset> Presets)> defaults)
        {
            var previous = s_TestDefaults;
            s_TestDefaults = defaults;
            return new RestoreDefaults(previous);
        }

        sealed class RestoreDefaults : IDisposable
        {
            readonly List<(PresetType Type, List<DefaultPreset> Presets)> m_Previous;
            internal RestoreDefaults(List<(PresetType Type, List<DefaultPreset> Presets)> previous) => m_Previous = previous;
            public void Dispose() => s_TestDefaults = m_Previous;
        }

        static SettingsFile s_CachedSettingsFile;
        static YText s_CachedSettingsBody;
        static List<(PresetType Type, List<DefaultPreset> Presets)> s_CachedDefaults;

        internal static void ResetDefaultsCache()
        {
            s_CachedSettingsFile = null;
            s_CachedSettingsBody = null;
            s_CachedDefaults = null;
        }

        /// <summary>The Preset Manager's default presets by type, as ProjectSettings/PresetManager.asset
        /// lists them: <c>serializedVersion &gt;= 2</c> reads <c>m_DefaultPresets</c>
        /// (<c>first</c>/<c>second</c>) only; <c>serializedVersion &lt; 2</c> (default 1) reads
        /// legacy v1 <c>m_DefaultList</c> (<c>type</c>/<c>defaultPresets</c>) only (measured in
        /// Unity 6000.0.71f1, tests/projects/defaultpresets --profile legacy-v1).</summary>
        static List<(PresetType Type, List<DefaultPreset> Presets)> ManagerDefaults()
        {
            if (s_TestDefaults != null) return s_TestDefaults;
            var file = SettingsAssets.AtPath("ProjectSettings/PresetManager.asset");
            var ytext = file?.Body;
            if (ytext == null) return new List<(PresetType, List<DefaultPreset>)>();
            if (ReferenceEquals(file, s_CachedSettingsFile) && ReferenceEquals(ytext, s_CachedSettingsBody) && s_CachedDefaults != null)
                return s_CachedDefaults;
            var result = new List<(PresetType, List<DefaultPreset>)>();
            var body = ytext.ToNode();
            if (body == null) return result;
            var resolver = new AssetReferences();
            if (PresetManager.IsLegacyV1(body))
                ReadDefaultPresetEntries(body.Get("m_DefaultList"), "type", "defaultPresets", isLegacyV1: true, resolver, result);
            else
                ReadDefaultPresetEntries(body.Get("m_DefaultPresets"), "first", "second", isLegacyV1: false, resolver, result);
            s_CachedSettingsFile = file;
            s_CachedSettingsBody = ytext;
            s_CachedDefaults = result;
            return result;
        }

        internal const string UnrecognizedV1EntryNotice = "UnityEditor.Presets.PresetManager (unrecognized v1 m_DefaultList entry)";

        static void ReadDefaultPresetEntries(
            YNode listNode, string typeKey, string presetsKey, bool isLegacyV1, AssetReferences resolver,
            List<(PresetType Type, List<DefaultPreset> Presets)> result)
        {
            if (listNode == null) return;
            if (listNode.Kind != YKind.Seq)
            {
                bool nonEmpty = listNode.Kind == YKind.Map
                    ? listNode.Keys.Length > 0
                    : listNode.Kind == YKind.Scalar && !string.IsNullOrWhiteSpace(listNode.Scalar);
                if (isLegacyV1 && nonEmpty)
                    Stubs.NotImplemented(UnrecognizedV1EntryNotice);
                return;
            }
            var seen = new HashSet<PresetType>();
            foreach (var entry in listNode.Seq())
            {
                var presetsNode = entry.Get(presetsKey);
                if (presetsNode == null || presetsNode.Kind != YKind.Seq)
                {
                    if (isLegacyV1)
                        Stubs.NotImplemented(UnrecognizedV1EntryNotice);
                    continue;
                }
                var type = PresetType.Read(entry.Get(typeKey), resolver);
                if (!seen.Add(type)) continue;
                var presets = new List<DefaultPreset>();
                foreach (var d in presetsNode.Seq())
                {
                    var reference = d.Ref("m_Preset");
                    var preset = reference.IsNull ? null : resolver.Resolve(reference, typeof(Preset)) as Preset;
                    presets.Add(new DefaultPreset(d.Str("m_Filter"), preset, d.Int("m_Disabled") == 0));
                }
                result.Add((type, presets));
            }
        }

        /// <summary>Whether ProjectSettings/PresetManager.asset holds any configured default preset
        /// entries for its <c>serializedVersion</c> on the measured release family (fast check for
        /// ObjectFactory and new imports).</summary>
        internal static bool HasConfiguredDefaults()
        {
            if (!Compat.EditorTitlebarMeasured) return false;
            if (s_TestDefaults != null) return s_TestDefaults.Count > 0;
            return PresetManager.HasConfiguredEntries(SettingsAssets.AtPath("ProjectSettings/PresetManager.asset")?.Body);
        }

        /// <summary>Applies all matching enabled default presets from ProjectSettings/PresetManager.asset
        /// to <paramref name="target"/> in order (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/defaultpresets).</summary>
        internal static void ApplyDefaultPresets(Object target)
        {
            if (target == null || !HasConfiguredDefaults()) return;
            var type = new PresetType(target);
            if (!type.IsValidDefault()) return;
            foreach (var preset in GetDefaultPresetsForObject(target))
                preset.ApplyTo(target);
        }

        internal const string UnsupportedFilterNotice =
            "UnityEditor.Presets.Preset.GetDefaultPresetsForObject (unsupported filter expression or target)";

        /// <summary>Whether a default preset's filter takes <paramref name="target"/> (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/presets defaults.* and
        /// tests/projects/defaultpresets edit.filter.*): an empty/blank filter takes every object;
        /// quoted <c>glob:"pattern"</c> tokens match case-sensitively (<c>**/</c> zero-or-more
        /// segments, <c>**</c> across <c>/</c>, <c>*</c> within a segment, <c>?</c> one non-<c>/</c>
        /// char) against a component's GameObject name, an importer's full assetPath (when the
        /// pattern contains <c>/</c>) or file name (otherwise), or a ScriptableObject's assetPath
        /// (when the pattern contains <c>/</c>) or object name (otherwise); plain name tokens match
        /// case-insensitively as substrings against the GameObject name, asset file stem, or
        /// ScriptableObject name; multiple tokens are ANDed. Unquoted <c>glob:</c>, search keywords
        /// (<c>t:</c>, <c>l:</c>, <c>ref:</c>, ...), unclosed quotes, and other target kinds are
        /// unmeasured and reported loudly.</summary>
        internal static bool FilterTakes(string filter, Object target)
        {
            if (string.IsNullOrEmpty(filter)) return true;
            if (target is not Component && target is not AssetImporter && target is not ScriptableObject)
            {
                Stubs.NotImplemented(UnsupportedFilterNotice);
                return false;
            }
            if (!TryTokenizeFilter(filter, out var tokens))
            {
                Stubs.NotImplemented(UnsupportedFilterNotice);
                return false;
            }
            // Validate target-dependent unmeasured forms before short-circuiting so unsupported
            // filters always report loudly.
            foreach (var token in tokens)
            {
                if (!token.IsGlob)
                {
                    if ((target is AssetImporter || (target is ScriptableObject so && IsAssetScriptableObject(so)))
                        && token.Value.IndexOf('.') >= 0)
                    {
                        Stubs.NotImplemented(UnsupportedFilterNotice);
                        return false;
                    }
                }
            }
            foreach (var token in tokens)
            {
                if (token.IsGlob)
                {
                    if (!MatchesGlob(token.Value, target)) return false;
                }
                else
                {
                    if (!MatchesName(token.Value, target)) return false;
                }
            }
            return true;
        }

        readonly struct FilterToken
        {
            internal readonly bool IsGlob;
            internal readonly string Value;
            internal FilterToken(bool isGlob, string value) { IsGlob = isGlob; Value = value; }
        }

        static readonly char[] s_UnsupportedGlobChars = { '[', ']', '(', ')', '|', '{', '}' };
        static readonly char[] s_UnsupportedWordChars = { ':', '|', '(', ')', '=', '<', '>', '[', ']', '*', '?' };

        static bool TryTokenizeFilter(string filter, out List<FilterToken> tokens)
        {
            tokens = new List<FilterToken>();
            int i = 0;
            int n = filter.Length;
            while (i < n)
            {
                while (i < n && (filter[i] == ' ' || filter[i] == '\t')) i++;
                if (i >= n) break;
                const string globPrefix = "glob:";
                if (i + globPrefix.Length <= n && string.Compare(filter, i, globPrefix, 0, globPrefix.Length, StringComparison.Ordinal) == 0)
                {
                    int qStart = i + globPrefix.Length;
                    if (qStart >= n || filter[qStart] != '"') return false;
                    int qEnd = filter.IndexOf('"', qStart + 1);
                    if (qEnd < 0) return false;
                    // Ensure token ends cleanly at whitespace or end.
                    int next = qEnd + 1;
                    if (next < n && filter[next] != ' ' && filter[next] != '\t') return false;
                    var pattern = filter.Substring(qStart + 1, qEnd - qStart - 1);
                    if (pattern.IndexOfAny(s_UnsupportedGlobChars) >= 0) return false;
                    tokens.Add(new FilterToken(true, pattern));
                    i = next;
                    continue;
                }
                if (filter[i] == '"') return false;
                int start = i;
                while (i < n && filter[i] != ' ' && filter[i] != '\t')
                {
                    if (filter[i] == '"') return false;
                    i++;
                }
                var word = filter.Substring(start, i - start);
                if (word[0] == '-' || word.IndexOfAny(s_UnsupportedWordChars) >= 0) return false;
                tokens.Add(new FilterToken(false, word));
            }
            return true;
        }

        static bool IsAssetScriptableObject(ScriptableObject so) =>
            so.IsPersistentAsset
            || (Native.IsReady && !string.IsNullOrEmpty(AssetDatabase.GetAssetPath(so)));

        static bool MatchesGlob(string pattern, Object target)
        {
            string candidate;
            if (target is Component component)
            {
                candidate = component.gameObject.name ?? "";
            }
            else if (target is AssetImporter importer)
            {
                candidate = (importer.assetPath ?? "").Replace('\\', '/');
            }
            else if (target is ScriptableObject so)
            {
                var path = (AssetDatabase.GetAssetPath(so) ?? "").Replace('\\', '/');
                candidate = !string.IsNullOrEmpty(path) ? path : (so.name ?? "");
            }
            else
            {
                return false;
            }
            // Matches Unity's GlobSearchUtilities.GlobToRegex ("^(.+/)?{regex}/?$"), confirmed in
            // Unity 6000.0.71f1 (tests/projects/defaultpresets edit.filter.*).
            return Regex.IsMatch(candidate, @"\A(?:.+/)?" + GlobToRegex(pattern) + @"/?\z");
        }

        static string TargetNameForPlainFilter(Object target)
        {
            if (target is Component component) return component.gameObject.name ?? "";
            if (target is AssetImporter importer) return System.IO.Path.GetFileNameWithoutExtension((importer.assetPath ?? "").Replace('\\', '/'));
            if (target is ScriptableObject so) return so.name ?? "";
            return null;
        }

        static bool MatchesName(string token, Object target)
        {
            var name = TargetNameForPlainFilter(target);
            return name != null && name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>References to assets, as a settings file holds them.</summary>
        internal sealed class AssetReferences : IReferenceResolver
        {
            public Object Resolve(ObjectRef reference, Type expected)
            {
                if (reference.IsNull || reference.Guid == null) return null;
                try { return AssetDatabaseRuntime.Load(reference.Guid, reference.FileId, expected ?? typeof(Object)); }
                catch (InvalidOperationException) { return null; }
            }
        }

        static string GlobToRegex(string pattern)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                    {
                        sb.Append("(?:.+/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else if (c == '*') sb.Append("[^/]*");
                else if (c == '?') sb.Append("[^/]");
                else sb.Append(Regex.Escape(c.ToString()));
            }
            return sb.ToString();
        }
    }

    /// <summary>Applies ProjectSettings/PresetManager.asset default presets to newly imported assets
    /// whose .meta was just created (Unity 6000.0:
    /// order -1000, gated on <see cref="AssetImporter.importSettingsMissing"/>).</summary>
    internal partial class PresetManagerPostProcessor : AssetPostprocessor
    {
        public PresetManagerPostProcessor() { }

        [Unbound.EditorFaithful("PresetManagerPostProcessor.GetPostprocessOrder returns -1000 (Unity 6000.0)")]
        public override int GetPostprocessOrder() => -1000;

        public void OnPreprocessAsset()
        {
            if (!Compat.EditorTitlebarMeasured) return;
            if (assetImporter != null && assetImporter.importSettingsMissing)
                Preset.ApplyDefaultPresets(assetImporter);
        }
    }
}
