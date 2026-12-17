using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor.Build.Player;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    public partial struct AssetBundleBuild
    {
        public string assetBundleName;
        public string assetBundleVariant;
        public string[] assetNames;
        public string[] addressableNames;
    }
}

namespace UnityEditor.Build.Content
{
    [Flags]
    public enum ContentBuildFlags
    {
        None = 0,
        DisableWriteTypeTree = 1,
        StripUnityVersion = 2,
        DevelopmentBuild = 4,
    }

    [Flags]
    public enum DependencyType
    {
        RecursiveOperation = 1,
        MissingReferences = 2,
        ValidReferences = 4,
        DefaultDependencies = 5,
    }

    public enum ProfileCaptureOptions
    {
        None = 0,
        IgnoreShortEvents = 1,
    }

    public enum ProfileEventType
    {
        Begin = 0,
        End = 1,
        Info = 2,
    }

    public enum FileType
    {
        NonAssetType = 0,
        DeprecatedCachedAssetType = 1,
        SerializedAssetType = 2,
        MetaAssetType = 3,
    }

    /// <summary>An object of an asset as the build pipeline names it: the asset's GUID and the
    /// object's local file id.</summary>
    [Serializable]
    public partial struct ObjectIdentifier : IEquatable<ObjectIdentifier>, IComparable<ObjectIdentifier>
    {
        internal GUID m_GUID;
        internal long m_LocalIdentifierInFile;
        internal FileType m_FileType;
        internal string m_FilePath;

        public GUID guid { get => m_GUID; internal set => m_GUID = value; }

        public long localIdentifierInFile { get => m_LocalIdentifierInFile; internal set => m_LocalIdentifierInFile = value; }

        public FileType fileType { get => m_FileType; internal set => m_FileType = value; }

        public string filePath { get => Compat.DefaultConstructorStateMeasured ? m_FilePath : m_FilePath ?? ""; internal set => m_FilePath = value; }

        public override string ToString() => $"{{guid: {m_GUID}, fileID: {m_LocalIdentifierInFile}, type: {m_FileType}, path: {filePath}}}";

        public int CompareTo(ObjectIdentifier other)
        {
            int c = m_GUID.CompareTo(other.m_GUID);
            if (c != 0) return c;
            c = m_LocalIdentifierInFile.CompareTo(other.m_LocalIdentifierInFile);
            if (c != 0) return c;
            c = m_FileType.CompareTo(other.m_FileType);
            return c != 0 ? c : string.CompareOrdinal(filePath, other.filePath);
        }

        public static bool operator ==(ObjectIdentifier a, ObjectIdentifier b) => a.Equals(b);

        public static bool operator !=(ObjectIdentifier a, ObjectIdentifier b) => !a.Equals(b);

        public static bool operator <(ObjectIdentifier a, ObjectIdentifier b) => a.CompareTo(b) < 0;

        public static bool operator >(ObjectIdentifier a, ObjectIdentifier b) => a.CompareTo(b) > 0;

        public override bool Equals(object obj) => obj is ObjectIdentifier other && Equals(other);

        public bool Equals(ObjectIdentifier other) =>
            m_GUID.Equals(other.m_GUID) && m_LocalIdentifierInFile == other.m_LocalIdentifierInFile && m_FileType == other.m_FileType && filePath == other.filePath;

        public override int GetHashCode() => HashCode.Combine(m_GUID, m_LocalIdentifierInFile, m_FileType, filePath);

        /// <summary>The object, loaded from its asset.</summary>
        public static Object ToObject(ObjectIdentifier objectId)
        {
            var guid = objectId.m_GUID.ToString();
            foreach (var o in AssetDatabaseRuntime.LoadAll(guid))
                if (AssetDatabaseRuntime.TryGetLocation(o, out _, out var local) && local == objectId.m_LocalIdentifierInFile) return o;
            return null;
        }

        public static int ToInstanceID(ObjectIdentifier objectId)
        {
            var o = ToObject(objectId);
            return o != null ? o.GetInstanceID() : 0;
        }

        public static bool TryGetObjectIdentifier(Object targetObject, out ObjectIdentifier objectId)
        {
            objectId = default;
            if (targetObject == null || !AssetDatabaseRuntime.TryGetLocation(targetObject, out var guid, out var local)) return false;
            objectId = Of(guid, local);
            return true;
        }

        public static bool TryGetObjectIdentifier(int instanceID, out ObjectIdentifier objectId)
        {
            var live = ObjectRegistry.FindById(instanceID);
            if (live != null) return TryGetObjectIdentifier(live, out objectId);
            if (AssetDatabaseRuntime.TryGetPersistentLocation(instanceID, out var guid, out var local))
            {
                objectId = Of(guid, local);
                return true;
            }
            objectId = default;
            return false;
        }

        internal static ObjectIdentifier Of(string guid, long localId)
        {
            if (string.Equals(guid, ContentBuildInterface.BuiltinExtraGuid, StringComparison.OrdinalIgnoreCase))
            {
                return new ObjectIdentifier
                {
                    m_GUID = new GUID(guid),
                    m_LocalIdentifierInFile = localId,
                    m_FileType = FileType.NonAssetType,
                    m_FilePath = "Resources/unity_builtin_extra",
                };
            }
            if (string.Equals(guid, ContentBuildInterface.BuiltinDefaultGuid, StringComparison.OrdinalIgnoreCase))
            {
                return new ObjectIdentifier
                {
                    m_GUID = new GUID(guid),
                    m_LocalIdentifierInFile = localId,
                    m_FileType = FileType.NonAssetType,
                    m_FilePath = "Library/unity default resources",
                };
            }
            var path = AssetDatabase.GUIDToAssetPath(guid);
            return new ObjectIdentifier
            {
                m_GUID = new GUID(guid),
                m_LocalIdentifierInFile = localId,
                // Assets in Unity's own format are serialized files; the others are imported.
                m_FileType = IsSerializedFile(path) ? FileType.SerializedAssetType : FileType.MetaAssetType,
                m_FilePath = "",
            };
        }

        internal static ObjectIdentifier Of(string guid, long localId, FileType fileType, string filePath = "")
        {
            return new ObjectIdentifier
            {
                m_GUID = string.IsNullOrEmpty(guid) ? default : new GUID(guid),
                m_LocalIdentifierInFile = localId,
                m_FileType = fileType,
                m_FilePath = filePath ?? "",
            };
        }

        internal static bool IsSerializedFile(string path)
        {
            var extension = Path.GetExtension(path ?? "").ToLowerInvariant();
            switch (extension)
            {
                case ".asset":
                case ".prefab":
                case ".unity":
                case ".mat":
                case ".anim":
                case ".controller":
                case ".overridecontroller":
                case ".physicmaterial":
                case ".physicsmaterial":
                case ".physicsmaterial2d":
                case ".mask":
                case ".rendertexture":
                case ".spriteatlas":
                case ".spriteatlasv2":
                case ".guiskin":
                case ".mixer":
                case ".playable":
                case ".signal":
                case ".lighting":
                case ".flare":
                case ".cubemap":
                case ".fontsettings":
                case ".terrainlayer":
                case ".brush":
                case ".preset":
                case ".shadervariants":
                    return true;
                default:
                    return false;
            }
        }
    }

    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public partial class AssetBundleInfo
    {
        string m_BundleName;
        List<AssetLoadInfo> m_BundleAssets;

        public AssetBundleInfo() { }

        public string bundleName { get => m_BundleName; set => m_BundleName = value; }
        public List<AssetLoadInfo> bundleAssets { get => m_BundleAssets; set => m_BundleAssets = value; }
    }

    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public partial class AssetLoadInfo
    {
        internal GUID m_Asset;
        internal string m_Address;
        internal List<ObjectIdentifier> m_IncludedObjects;
        internal List<ObjectIdentifier> m_ReferencedObjects;

        public AssetLoadInfo() { }

        public GUID asset { get => m_Asset; set => m_Asset = value; }
        public string address { get => m_Address; set => m_Address = value; }
        public List<ObjectIdentifier> includedObjects { get => m_IncludedObjects; set => m_IncludedObjects = value; }
        public List<ObjectIdentifier> referencedObjects { get => m_ReferencedObjects; set => m_ReferencedObjects = value; }
    }

    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public partial class SceneBundleInfo
    {
        string m_BundleName;
        List<SceneLoadInfo> m_BundleScenes;

        public SceneBundleInfo() { }

        public string bundleName { get => m_BundleName; set => m_BundleName = value; }
        public List<SceneLoadInfo> bundleScenes { get => m_BundleScenes; set => m_BundleScenes = value; }
    }

    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public partial class SceneLoadInfo
    {
        GUID m_Asset;
        string m_Address;
        string m_InternalName;

        public SceneLoadInfo() { }

        public GUID asset { get => m_Asset; set => m_Asset = value; }
        public string address { get => m_Address; set => m_Address = value; }
        public string internalName { get => m_InternalName; set => m_InternalName = value; }
    }

    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public partial class PreloadInfo
    {
        internal List<ObjectIdentifier> m_PreloadObjects;

        public PreloadInfo() { }

        public List<ObjectIdentifier> preloadObjects { get => m_PreloadObjects; set => m_PreloadObjects = value; }
    }

    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public partial class SerializationInfo
    {
        internal ObjectIdentifier m_SerializationObject;
        internal long m_SerializationIndex;

        public SerializationInfo() { }

        public ObjectIdentifier serializationObject { get => m_SerializationObject; set => m_SerializationObject = value; }
        public long serializationIndex { get => m_SerializationIndex; set => m_SerializationIndex = value; }
    }

    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public partial class WriteCommand
    {
        string m_FileName;
        string m_InternalName;
        List<SerializationInfo> m_SerializeObjects;

        public WriteCommand() { }

        public string fileName { get => m_FileName; set => m_FileName = value; }
        public string internalName { get => m_InternalName; set => m_InternalName = value; }
        public List<SerializationInfo> serializeObjects { get => m_SerializeObjects; set => m_SerializeObjects = value; }
    }

    [Serializable]
    internal partial struct BuildTargetSelection
    {
        internal BuildTarget platform;
        internal int subTarget;
        internal int extendedPlatform;
        internal int isEditor;

        internal BuildTargetSelection(BuildTarget platform, int subTarget, bool extended = false, bool isEditor = false)
        {
            this.platform = platform;
            this.subTarget = subTarget;
            this.extendedPlatform = extended ? 1 : 0;
            this.isEditor = isEditor ? 1 : 0;
        }
    }

    [Serializable]
    public partial struct BuildSettings
    {
        internal TypeDB m_TypeDB;
        internal BuildTargetSelection m_Target;
        internal BuildTargetGroup m_Group;
        internal ContentBuildFlags m_BuildFlags;

        public TypeDB typeDB { get => m_TypeDB; set => m_TypeDB = value; }
        internal BuildTargetSelection buildTargetSelection { get => m_Target; set => m_Target = value; }
        public BuildTarget target { get => m_Target.platform; set => m_Target.platform = value; }
        public int subtarget { get => m_Target.subTarget; set => m_Target.subTarget = value; }
        public BuildTargetGroup group { get => m_Group; set => m_Group = value; }
        public ContentBuildFlags buildFlags { get => m_BuildFlags; set => m_BuildFlags = value; }
    }

    [Serializable]
    public partial struct BuildUsageTagGlobal
    {
        internal uint m_LightmapModesUsed;
        internal uint m_LegacyLightmapModesUsed;
        internal uint m_DynamicLightmapsUsed;
        internal uint m_FogModesUsed;
        internal uint m_BrgShaderStripModeMask;
        internal bool m_ForceInstancingStrip;
        internal bool m_ForceInstancingKeep;
        internal bool m_ShadowMasksUsed;
        internal bool m_SubtractiveUsed;
        internal bool m_HybridRendererPackageUsed;
        internal bool m_BuildForServer;
        internal bool m_LODFadeCrossfade;

        public static BuildUsageTagGlobal operator |(BuildUsageTagGlobal x, BuildUsageTagGlobal y)
        {
            return new BuildUsageTagGlobal
            {
                m_LightmapModesUsed = x.m_LightmapModesUsed | y.m_LightmapModesUsed,
                m_LegacyLightmapModesUsed = x.m_LegacyLightmapModesUsed | y.m_LegacyLightmapModesUsed,
                m_DynamicLightmapsUsed = x.m_DynamicLightmapsUsed | y.m_DynamicLightmapsUsed,
                m_FogModesUsed = x.m_FogModesUsed | y.m_FogModesUsed,
                m_BrgShaderStripModeMask = x.m_BrgShaderStripModeMask | y.m_BrgShaderStripModeMask,
                m_ForceInstancingStrip = x.m_ForceInstancingStrip || y.m_ForceInstancingStrip,
                m_ForceInstancingKeep = x.m_ForceInstancingKeep || y.m_ForceInstancingKeep,
                m_ShadowMasksUsed = x.m_ShadowMasksUsed || y.m_ShadowMasksUsed,
                m_SubtractiveUsed = x.m_SubtractiveUsed || y.m_SubtractiveUsed,
                m_HybridRendererPackageUsed = x.m_HybridRendererPackageUsed || y.m_HybridRendererPackageUsed,
                m_BuildForServer = x.m_BuildForServer || y.m_BuildForServer,
                m_LODFadeCrossfade = x.m_LODFadeCrossfade || y.m_LODFadeCrossfade,
            };
        }
    }

    public partial class BuildUsageCache : IDisposable
    {
        public BuildUsageCache() { }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        [Unbound.EditorFaithful("managed BuildUsageCache holds no unmanaged native handle")]
        protected virtual void Dispose(bool disposing) { }
    }

    [Serializable]
    public partial class BuildUsageTagSet : ISerializable, IDisposable
    {
        readonly HashSet<ObjectIdentifier> m_Objects = new HashSet<ObjectIdentifier>();

        public BuildUsageTagSet() { }

        protected BuildUsageTagSet(System.Runtime.Serialization.SerializationInfo info, StreamingContext context)
        {
            if (info != null)
            {
                try
                {
                    var json = info.GetString("json");
                    if (!string.IsNullOrEmpty(json))
                        DeserializeFromJson(json);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        [Unbound.EditorFaithful("managed BuildUsageTagSet holds no unmanaged native handle")]
        protected virtual void Dispose(bool disposing)
        {
            if (disposing) m_Objects.Clear();
        }

        internal void AddObject(ObjectIdentifier id) => m_Objects.Add(id);

        public ObjectIdentifier[] GetObjectIdentifiers()
        {
            var arr = new ObjectIdentifier[m_Objects.Count];
            m_Objects.CopyTo(arr);
            Array.Sort(arr);
            return arr;
        }

        public void UnionWith(BuildUsageTagSet other)
        {
            if (other == null) return;
            foreach (var id in other.m_Objects)
                m_Objects.Add(id);
        }

        public void FilterToSubset(ObjectIdentifier[] objectIds)
        {
            if (objectIds == null)
            {
                m_Objects.Clear();
                return;
            }
            var keep = new HashSet<ObjectIdentifier>(objectIds);
            m_Objects.IntersectWith(keep);
        }

        public Hash128 GetHash128() => Hash128.Compute(SerializeToJson());

        internal string SerializeToJson()
        {
            var ids = GetObjectIdentifiers();
            var sb = new StringBuilder();
            for (int i = 0; i < ids.Length; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(ids[i].m_GUID.ToString()).Append('|').Append(ids[i].m_LocalIdentifierInFile)
                    .Append('|').Append((int)ids[i].m_FileType).Append('|').Append(ids[i].m_FilePath ?? "");
            }
            return sb.ToString();
        }

        internal void DeserializeFromJson(string data)
        {
            m_Objects.Clear();
            if (string.IsNullOrEmpty(data)) return;
            foreach (var line in data.Split('\n'))
            {
                if (string.IsNullOrEmpty(line)) continue;
                var parts = line.Split('|');
                if (parts.Length < 4) continue;
                if (long.TryParse(parts[1], out var lid) && int.TryParse(parts[2], out var ft))
                    m_Objects.Add(ObjectIdentifier.Of(parts[0], lid, (FileType)ft, parts[3]));
            }
        }

        internal byte[] SerializeToBinary() => Encoding.UTF8.GetBytes(SerializeToJson());

        internal void DeserializeFromBinary([Out] byte[] data)
        {
            DeserializeFromJson(data != null ? Encoding.UTF8.GetString(data) : "");
        }

        internal string GetBuildUsageJson(ObjectIdentifier objectId) => "{}";

        public override bool Equals(object obj) => obj is BuildUsageTagSet other && GetHash128() == other.GetHash128();

        public override int GetHashCode() => GetHash128().GetHashCode();

        public void GetObjectData(System.Runtime.Serialization.SerializationInfo info, StreamingContext context)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            info.AddValue("json", SerializeToJson());
        }
    }

    [Serializable]
    public partial class BuildReferenceMap : ISerializable, IDisposable
    {
        readonly Dictionary<ObjectIdentifier, (string InternalFileName, long SerializationIndex)> m_Map =
            new Dictionary<ObjectIdentifier, (string, long)>();

        public BuildReferenceMap() { }

        protected BuildReferenceMap(System.Runtime.Serialization.SerializationInfo info, StreamingContext context)
        {
            if (info != null)
            {
                try
                {
                    var json = info.GetString("json");
                    if (!string.IsNullOrEmpty(json))
                        DeserializeFromJson(json);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        [Unbound.EditorFaithful("managed BuildReferenceMap holds no unmanaged native handle")]
        protected virtual void Dispose(bool disposing)
        {
            if (disposing) m_Map.Clear();
        }

        internal IReadOnlyDictionary<ObjectIdentifier, (string InternalFileName, long SerializationIndex)> Entries => m_Map;

        public void AddMapping(string internalFileName, long serializationIndex, ObjectIdentifier objectID, bool overwrite = false)
        {
            if (overwrite || !m_Map.ContainsKey(objectID))
                m_Map[objectID] = (internalFileName ?? "", serializationIndex);
        }

        public void AddMappings(string internalFileName, SerializationInfo[] objectIDs, bool overwrite = false)
        {
            if (objectIDs == null) return;
            foreach (var s in objectIDs)
            {
                if (s != null)
                    AddMapping(internalFileName, s.m_SerializationIndex, s.m_SerializationObject, overwrite);
            }
        }

        public void FilterToSubset(ObjectIdentifier[] objectIds)
        {
            if (objectIds == null)
            {
                m_Map.Clear();
                return;
            }
            var keep = new HashSet<ObjectIdentifier>(objectIds);
            var remove = new List<ObjectIdentifier>();
            foreach (var k in m_Map.Keys)
                if (!keep.Contains(k)) remove.Add(k);
            foreach (var k in remove)
                m_Map.Remove(k);
        }

        public Hash128 GetHash128() => Hash128.Compute(SerializeToJson());

        internal string SerializeToJson()
        {
            var keys = new List<ObjectIdentifier>(m_Map.Keys);
            keys.Sort();
            var sb = new StringBuilder();
            for (int i = 0; i < keys.Count; i++)
            {
                var k = keys[i];
                var v = m_Map[k];
                if (i > 0) sb.Append('\n');
                sb.Append(k.m_GUID.ToString()).Append('|').Append(k.m_LocalIdentifierInFile)
                    .Append('|').Append((int)k.m_FileType).Append('|').Append(k.m_FilePath ?? "")
                    .Append('|').Append(v.InternalFileName).Append('|').Append(v.SerializationIndex);
            }
            return sb.ToString();
        }

        internal void DeserializeFromJson(string data)
        {
            m_Map.Clear();
            if (string.IsNullOrEmpty(data)) return;
            foreach (var line in data.Split('\n'))
            {
                if (string.IsNullOrEmpty(line)) continue;
                var parts = line.Split('|');
                if (parts.Length < 6) continue;
                if (long.TryParse(parts[1], out var lid) && int.TryParse(parts[2], out var ft) && long.TryParse(parts[5], out var sidx))
                    m_Map[ObjectIdentifier.Of(parts[0], lid, (FileType)ft, parts[3])] = (parts[4], sidx);
            }
        }

        internal byte[] SerializeToBinary() => Encoding.UTF8.GetBytes(SerializeToJson());

        internal void DeserializeFromBinary([Out] byte[] data)
        {
            DeserializeFromJson(data != null ? Encoding.UTF8.GetString(data) : "");
        }

        public override bool Equals(object obj) => obj is BuildReferenceMap other && GetHash128() == other.GetHash128();

        public override int GetHashCode() => GetHash128().GetHashCode();

        public void GetObjectData(System.Runtime.Serialization.SerializationInfo info, StreamingContext context)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            info.AddValue("json", SerializeToJson());
        }
    }

    [Serializable]
    public partial struct ResourceFile
    {
        [SerializeField] internal string m_FileName;
        [SerializeField] internal string m_FileAlias;
        [SerializeField] internal bool m_SerializedFile;

        public string fileName { get => m_FileName; set => m_FileName = value; }
        public string fileAlias { get => m_FileAlias; set => m_FileAlias = value; }
        public bool serializedFile { get => m_SerializedFile; set => m_SerializedFile = value; }
    }

    [Serializable]
    public partial struct SerializedLocation
    {
        internal string m_FileName;
        internal ulong m_Offset;
        internal ulong m_Size;

        public string fileName => m_FileName;
        public ulong offset => m_Offset;
        public ulong size => m_Size;
    }

    [Serializable]
    public partial struct ObjectSerializedInfo
    {
        internal ObjectIdentifier m_SerializedObject;
        internal SerializedLocation m_Header;
        internal SerializedLocation m_RawData;

        public ObjectIdentifier serializedObject => m_SerializedObject;
        public SerializedLocation header => m_Header;
        public SerializedLocation rawData => m_RawData;
    }

    [Serializable]
    public partial struct ExternalFileReference
    {
        internal string m_filePath;
        internal int m_type;
        internal GUID m_guid;

        public string filePath => m_filePath;
        public int type => m_type;
        public GUID guid => m_guid;
    }

    [Serializable]
    public partial struct WriteResult
    {
        internal ObjectSerializedInfo[] m_SerializedObjects;
        internal ResourceFile[] m_ResourceFiles;
        internal Type[] m_IncludedTypes;
        internal string[] m_IncludedSerializeReferenceFQN;
        internal ExternalFileReference[] m_ExternalFileReferences;

        public ReadOnlyCollection<ObjectSerializedInfo> serializedObjects =>
            Array.AsReadOnly(m_SerializedObjects);
        public ReadOnlyCollection<ResourceFile> resourceFiles =>
            Array.AsReadOnly(m_ResourceFiles);
        public ReadOnlyCollection<Type> includedTypes =>
            Array.AsReadOnly(m_IncludedTypes);
        public ReadOnlyCollection<string> includedSerializeReferenceFQN =>
            Array.AsReadOnly(m_IncludedSerializeReferenceFQN);
        public ReadOnlyCollection<ExternalFileReference> externalFileReferences =>
            Array.AsReadOnly(m_ExternalFileReferences);
    }

    public partial struct WriteParameters
    {
        public WriteCommand writeCommand;
        public BuildSettings settings;
        public BuildUsageTagGlobal globalUsage;
        public BuildUsageTagSet usageSet;
        public BuildReferenceMap referenceMap;
        public AssetBundleInfo bundleInfo;
        public PreloadInfo preloadInfo;
    }

    public partial struct WriteSceneParameters
    {
        public string scenePath;
        public WriteCommand writeCommand;
        public BuildSettings settings;
        public BuildUsageTagGlobal globalUsage;
        public BuildUsageTagSet usageSet;
        public BuildReferenceMap referenceMap;
        public PreloadInfo preloadInfo;
        public SceneBundleInfo sceneBundleInfo;
    }

    public partial struct WriteManagerParameters
    {
        public BuildSettings settings;
        public BuildUsageTagGlobal globalUsage;
        public BuildReferenceMap referenceMap;
    }

    [Serializable]
    public partial struct SceneDependencyInfo
    {
        internal string m_Scene;
        internal ObjectIdentifier[] m_ReferencedObjects;
        internal Type[] m_IncludedTypes;
        internal BuildUsageTagGlobal m_GlobalUsage;

        public string scene => m_Scene;
        [Obsolete("processedScene has been deprecated.")]
        public string processedScene => m_Scene;
        public ReadOnlyCollection<ObjectIdentifier> referencedObjects =>
            Array.AsReadOnly(m_ReferencedObjects);
        public ReadOnlyCollection<Type> includedTypes =>
            Array.AsReadOnly(m_IncludedTypes);
        public BuildUsageTagGlobal globalUsage => m_GlobalUsage;
    }

    [Serializable]
    public partial struct GameManagerDependencyInfo
    {
        internal ObjectIdentifier[] m_ManagerObjects;
        internal ObjectIdentifier[] m_ReferencedObjects;
        internal Type[] m_IncludedTypes;

        public ReadOnlyCollection<ObjectIdentifier> managerObjects =>
            Array.AsReadOnly(m_ManagerObjects);
        public ReadOnlyCollection<ObjectIdentifier> referencedObjects =>
            Array.AsReadOnly(m_ReferencedObjects);
        public ReadOnlyCollection<Type> includedTypes =>
            Array.AsReadOnly(m_IncludedTypes);
    }

    public partial struct ContentBuildProfileEvent
    {
        public ulong TimeMicroseconds;
        public string Name;
        public string Metadata;
        public ProfileEventType Type;
    }

    public static partial class ContentBuildInterface
    {
        internal const string BuiltinDefaultGuid = "0000000000000000e000000000000000";
        internal const string BuiltinExtraGuid = "0000000000000000f000000000000000";

        sealed class InspectedAssetCacheEntry
        {
            public string Guid = "";
            public FileType FileType;
            public bool IsScripted;
            public string ScriptedYaml;
            public List<(long LocalId, int ClassId, bool IsMain, bool IsRepresentation, string ScriptGuid, long ScriptLocalId)> Objects = new();
            public Dictionary<long, List<(string TargetGuid, long TargetLocalId)>> RefsBySource = new();
            public List<(string TargetGuid, long TargetLocalId)> AllRefs = new();
        }

        static readonly Dictionary<string, InspectedAssetCacheEntry> s_InspectCache =
            new Dictionary<string, InspectedAssetCacheEntry>(StringComparer.OrdinalIgnoreCase);
        static readonly object s_CacheLock = new object();

        internal static void ClearInspectCache()
        {
            lock (s_CacheLock) s_InspectCache.Clear();
        }

        static InspectedAssetCacheEntry InspectAssetByGuid(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            string key = guid.ToLowerInvariant();
            if (key == BuiltinDefaultGuid || key == BuiltinExtraGuid)
                return null;
            lock (s_CacheLock)
            {
                if (s_InspectCache.TryGetValue(key, out var cached))
                    return cached;
            }
            if (!Native.IsReady && Native.CallOverride == null) return null;
            var entry = CallInspectNative($"{{\"guid\":\"{JsonEncodedText.Encode(key)}\"}}");
            if (entry == null) return null;
            if (ShouldInspectViaScriptedImporter(key, entry))
                PopulateScriptedAssetInspectEntry(key, entry);
            lock (s_CacheLock)
            {
                s_InspectCache[key] = entry;
            }
            return entry;
        }

        static bool ShouldInspectViaScriptedImporter(string guid, InspectedAssetCacheEntry entry)
        {
            if (entry.IsScripted) return true;
            if (entry.Objects.Count == 1 && entry.Objects[0].ClassId == 1029)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path) && ScriptedImports.ForExtension(path) != null)
                    return true;
            }
            return false;
        }

        static void PopulateScriptedAssetInspectEntry(string guid, InspectedAssetCacheEntry entry)
        {
            try
            {
                var loaded = AssetDatabaseRuntime.LoadFile(guid);
                if (loaded == null || loaded.Objects.Count == 0)
                    return;

                var sorted = new List<KeyValuePair<long, Object>>(loaded.Objects);
                sorted.Sort((a, b) => a.Key.CompareTo(b.Key));

                var objects = new List<(long LocalId, int ClassId, bool IsMain, bool IsRepresentation, string ScriptGuid, long ScriptLocalId)>(sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                {
                    var obj = sorted[i].Value;
                    if (obj == null || !ObjectIsSupportedInBuild(obj) || !EditorYamlWriter.CanWriteScriptedObject(obj))
                        continue;
                    long localId = sorted[i].Key;
                    var type = obj.GetType();
                    bool isScript = SerializedTree.IsScript(obj);
                    int classId = isScript ? 114 : EngineTypes.EngineClassIdOf(type);
                    if (classId <= 0) classId = 114;
                    bool isMain = ReferenceEquals(obj, loaded.MainObject);
                    bool isRep = isMain || (classId != 1 && classId != 4 && classId != 224);
                    string scriptGuid = null;
                    long scriptLocalId = 11500000L;
                    if (isScript && GameDomain.ScriptOf(type) is { } own)
                    {
                        scriptGuid = own.Guid;
                        scriptLocalId = own.FileId;
                    }
                    objects.Add((localId, classId, isMain, isRep, scriptGuid, scriptLocalId));
                }

                if (objects.Count == 0)
                {
                    Debug.LogWarning($"Unbound: ScriptedImporter asset {guid} produced no serializable build objects; keeping fallback metadata");
                    return;
                }

                if (!EditorYamlWriter.TryWriteScriptedObjects(loaded.Objects, loaded.MainObject, ObjectIsSupportedInBuild, out _, out string yaml))
                {
                    Debug.LogWarning($"Unbound: ScriptedImporter asset {guid} failed YAML serialization; keeping fallback metadata");
                    return;
                }

                entry.Objects = objects;
                entry.IsScripted = true;
                entry.ScriptedYaml = yaml;
                ExtractScriptedYamlReferences(guid, yaml, entry);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: ScriptedImporter inspection for {guid} failed: {e.Message}");
            }
        }

        static void ExtractScriptedYamlReferences(string ownerGuid, string yaml, InspectedAssetCacheEntry entry)
        {
            if (string.IsNullOrEmpty(yaml)) return;
            string normOwnerGuid = ownerGuid.ToLowerInvariant();
            long currentLocalId = 0;
            int pos = 0;
            while (pos < yaml.Length)
            {
                int nl = yaml.IndexOf('\n', pos);
                int lineEnd = nl >= 0 ? nl : yaml.Length;
                var line = yaml.AsSpan(pos, lineEnd - pos);
                if (line.StartsWith("--- !u!"))
                {
                    int amp = line.IndexOf('&');
                    if (amp >= 0 && long.TryParse(line.Slice(amp + 1).Trim(), out long docId))
                        currentLocalId = docId;
                }
                else if (currentLocalId != 0)
                {
                    int search = pos;
                    while (search < lineEnd)
                    {
                        int fidIdx = yaml.IndexOf("fileID:", search, lineEnd - search, StringComparison.Ordinal);
                        if (fidIdx < 0) break;
                        int close = yaml.IndexOf('}', fidIdx, lineEnd - fidIdx);
                        if (close < 0) break;

                        int idStart = fidIdx + 7;
                        int commaAfterId = yaml.IndexOf(',', idStart, close - idStart);
                        int idEnd = commaAfterId > idStart ? commaAfterId : close;
                        if (idEnd > idStart
                            && long.TryParse(yaml.AsSpan(idStart, idEnd - idStart).Trim(), out long targetFid)
                            && targetFid != 0)
                        {
                            int guidIdx = yaml.IndexOf("guid:", fidIdx, close - fidIdx, StringComparison.Ordinal);
                            string targetGuid = null;
                            if (guidIdx > 0)
                            {
                                int gStart = guidIdx + 5;
                                int gEnd = yaml.IndexOf(',', gStart, close - gStart);
                                if (gEnd < 0) gEnd = close;
                                string parsedGuid = yaml.Substring(gStart, gEnd - gStart).Trim().ToLowerInvariant();
                                if (parsedGuid.Length == 32)
                                    targetGuid = parsedGuid;
                            }
                            else
                            {
                                targetGuid = normOwnerGuid;
                            }

                            if (!string.IsNullOrEmpty(targetGuid)
                                && !(string.Equals(targetGuid, normOwnerGuid, StringComparison.OrdinalIgnoreCase)
                                     && targetFid == currentLocalId))
                            {
                                if (!entry.RefsBySource.TryGetValue(currentLocalId, out var list))
                                {
                                    list = new List<(string, long)>();
                                    entry.RefsBySource[currentLocalId] = list;
                                }
                                list.Add((targetGuid, targetFid));
                                entry.AllRefs.Add((targetGuid, targetFid));
                            }
                        }
                        search = close + 1;
                    }
                }
                pos = nl >= 0 ? nl + 1 : yaml.Length;
            }
        }

        static InspectedAssetCacheEntry InspectAssetByPath(string sceneOrFilePath, bool isScene)
        {
            if (string.IsNullOrEmpty(sceneOrFilePath)) return null;
            if (!Native.IsReady && Native.CallOverride == null)
                return InspectYamlFallback(sceneOrFilePath);
            string field = isScene ? "scenePath" : "filePath";
            return CallInspectNative($"{{\"{field}\":\"{JsonEncodedText.Encode(sceneOrFilePath)}\"}}");
        }

        static InspectedAssetCacheEntry InspectYamlFallback(string path)
        {
            if (!File.Exists(path)) return null;
            var entry = new InspectedAssetCacheEntry { FileType = FileType.SerializedAssetType };
            try
            {
                string text = File.ReadAllText(path);
                if (!text.StartsWith("%YAML", StringComparison.Ordinal)) return entry;
                int pos = 0;
                while ((pos = text.IndexOf("fileID:", pos, StringComparison.Ordinal)) >= 0)
                {
                    int close = text.IndexOf('}', pos);
                    if (close < 0) break;
                    int guidIdx = text.IndexOf("guid:", pos, close - pos, StringComparison.Ordinal);
                    if (guidIdx > 0)
                    {
                        int idStart = pos + 7;
                        int idEnd = text.IndexOf(',', idStart, close - idStart);
                        if (idEnd > idStart
                            && long.TryParse(text.AsSpan(idStart, idEnd - idStart).Trim(), out long fid)
                            && fid != 0)
                        {
                            int gStart = guidIdx + 5;
                            int gEnd = text.IndexOf(',', gStart, close - gStart);
                            if (gEnd < 0) gEnd = close;
                            string guid = text.Substring(gStart, gEnd - gStart).Trim().ToLowerInvariant();
                            if (guid.Length == 32)
                                entry.AllRefs.Add((guid, fid));
                        }
                    }
                    pos = close + 1;
                }
            }
            catch { }
            return entry;
        }

        static InspectedAssetCacheEntry CallInspectNative(string payload)
        {
            var entry = new InspectedAssetCacheEntry();
            try
            {
                var raw = Native.Call("content-build-inspect-asset", payload);
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                entry.Guid = root.TryGetProperty("guid", out var gEl) ? (gEl.GetString() ?? "") : "";
                entry.FileType = root.TryGetProperty("fileType", out var ftEl) ? (FileType)ftEl.GetInt32() : FileType.NonAssetType;
                entry.IsScripted = root.TryGetProperty("isScripted", out var scEl) && scEl.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("objects", out var objsEl))
                {
                    foreach (var o in objsEl.EnumerateArray())
                    {
                        long lid = o.GetProperty("localId").GetInt64();
                        int cid = o.GetProperty("classId").GetInt32();
                        bool isMain = o.TryGetProperty("isMain", out var mEl) && mEl.GetBoolean();
                        bool isRep = o.TryGetProperty("isRepresentation", out var rEl) && rEl.GetBoolean();
                        string sg = o.TryGetProperty("scriptGuid", out var sgEl) && sgEl.ValueKind == JsonValueKind.String
                            ? sgEl.GetString()
                            : null;
                        long slid = o.TryGetProperty("scriptLocalId", out var slEl) && slEl.ValueKind == JsonValueKind.Number
                            ? slEl.GetInt64()
                            : 11500000L;
                        entry.Objects.Add((lid, cid, isMain, isRep, sg, slid));
                    }
                }
                if (root.TryGetProperty("references", out var refsEl))
                {
                    foreach (var r in refsEl.EnumerateArray())
                    {
                        long srcId = r.GetProperty("sourceLocalId").GetInt64();
                        string tGuid = r.GetProperty("targetGuid").GetString() ?? "";
                        long tId = r.GetProperty("targetLocalId").GetInt64();
                        if (!entry.RefsBySource.TryGetValue(srcId, out var list))
                        {
                            list = new List<(string, long)>();
                            entry.RefsBySource[srcId] = list;
                        }
                        list.Add((tGuid, tId));
                        entry.AllRefs.Add((tGuid, tId));
                    }
                }
                return entry;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: ContentBuildInterface inspect failed: {e.Message}");
                return null;
            }
        }

        public static AssetBundleBuild[] GenerateAssetBundleBuilds()
        {
            var names = AssetDatabase.GetAllAssetBundleNames();
            if (names == null || names.Length == 0) return Array.Empty<AssetBundleBuild>();
            var builds = new List<AssetBundleBuild>(names.Length);
            foreach (var name in names)
            {
                var assets = AssetDatabase.GetAssetPathsFromAssetBundle(name);
                if (assets == null || assets.Length == 0) continue;
                builds.Add(new AssetBundleBuild
                {
                    assetBundleName = name,
                    assetNames = assets,
                });
            }
            return builds.ToArray();
        }

        static int ReadSettingInt(YText body, string key) =>
            body?.Get(key) is { } node && int.TryParse(node.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v) ? v : 0;

        public static BuildUsageTagGlobal GetGlobalUsageFromGraphicsSettings()
        {
            var tag = default(BuildUsageTagGlobal);
            var body = EditorHooks.Current.ReadSettingsAssetBody("GraphicsSettings");
            if (body != null)
            {
                int lightmapStripping = ReadSettingInt(body, "m_LightmapStripping");
                if (lightmapStripping != 0)
                {
                    if (ReadSettingInt(body, "m_LightmapKeepPlain") != 0) tag.m_LightmapModesUsed |= 1u;
                    if (ReadSettingInt(body, "m_LightmapKeepDirCombined") != 0) tag.m_LightmapModesUsed |= 2u;
                    if (ReadSettingInt(body, "m_LightmapKeepDynamicPlain") != 0) tag.m_DynamicLightmapsUsed |= 1u;
                    if (ReadSettingInt(body, "m_LightmapKeepDynamicDirCombined") != 0) tag.m_DynamicLightmapsUsed |= 2u;
                    if (ReadSettingInt(body, "m_LightmapKeepShadowMask") != 0) tag.m_ShadowMasksUsed = true;
                    if (ReadSettingInt(body, "m_LightmapKeepSubtractive") != 0) tag.m_SubtractiveUsed = true;
                }

                int fogStripping = ReadSettingInt(body, "m_FogStripping");
                if (fogStripping != 0)
                {
                    if (ReadSettingInt(body, "m_FogKeepLinear") != 0) tag.m_FogModesUsed |= 1u << (int)FogMode.Linear;
                    if (ReadSettingInt(body, "m_FogKeepExp") != 0) tag.m_FogModesUsed |= 1u << (int)FogMode.Exponential;
                    if (ReadSettingInt(body, "m_FogKeepExp2") != 0) tag.m_FogModesUsed |= 1u << (int)FogMode.ExponentialSquared;
                }
                else if (RenderSettings.fog)
                {
                    tag.m_FogModesUsed |= 1u << (int)RenderSettings.fogMode;
                }

                int instancingStripping = ReadSettingInt(body, "m_InstancingStripping");
                tag.m_ForceInstancingStrip = instancingStripping == 1;
                tag.m_ForceInstancingKeep = instancingStripping == 2;

                int brgStripping = ReadSettingInt(body, "m_BrgStripping");
                tag.m_BrgShaderStripModeMask = 1u << Math.Clamp(brgStripping, 0, 31);
            }
            else
            {
                if (RenderSettings.fog)
                    tag.m_FogModesUsed |= 1u << (int)RenderSettings.fogMode;
                tag.m_BrgShaderStripModeMask = 1u;
            }

            tag.m_HybridRendererPackageUsed =
                PackageManager.PackageInfo.IsPackageRegistered("com.unity.rendering.hybrid")
                || PackageManager.PackageInfo.IsPackageRegistered("com.unity.entities.graphics");
            tag.m_LODFadeCrossfade = QualitySettings.enableLODCrossFade;
            return tag;
        }

        public static BuildUsageTagGlobal GetGlobalUsageFromActiveScene(BuildTarget target)
        {
            var tag = default(BuildUsageTagGlobal);
            var lightmaps = LightmapSettings.lightmaps;
            if (lightmaps != null && lightmaps.Length > 0)
            {
                tag.m_LightmapModesUsed |= LightmapSettings.lightmapsMode == LightmapsMode.CombinedDirectional ? 2u : 1u;
                for (int i = 0; i < lightmaps.Length; i++)
                {
                    if (lightmaps[i]?.shadowMask != null)
                    {
                        tag.m_ShadowMasksUsed = true;
                        break;
                    }
                }
#pragma warning disable CS0618
                if (LightmapEditorSettings.mixedBakeMode == MixedLightingMode.Subtractive)
                    tag.m_SubtractiveUsed = true;
#pragma warning restore CS0618
            }

            if (RenderSettings.fog)
                tag.m_FogModesUsed |= 1u << (int)RenderSettings.fogMode;

            tag.m_LODFadeCrossfade = HasActiveSceneLodCrossFadeUsage();
            return tag;
        }

        static bool HasActiveSceneLodCrossFadeUsage()
        {
            var groups = Object.FindObjectsByType<LODGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < groups.Length; i++)
            {
                if (groups[i] != null && groups[i].fadeMode == LODFadeMode.CrossFade)
                    return true;
            }
            return false;
        }

        public static bool ObjectIsSupportedInBuild(Object targetObject)
        {
            if (targetObject == null) return false;
            if ((targetObject.HideFlagsNoThrow & HideFlags.DontSaveInBuild) != 0) return false;
            var type = targetObject.GetType();
            if (type.Assembly == typeof(Editor).Assembly) return false;
            if (IsEditorOnlyGameAssembly(type.Assembly)) return false;
            return true;
        }

        static bool IsEditorOnlyGameAssembly(Assembly assembly)
        {
            if (assembly == null) return false;
            string name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name)) return false;
            foreach (var desc in GameDomain.Descriptions)
            {
                if (desc != null && desc.Editor && string.Equals(desc.Name, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        internal static ObjectIdentifier[] OrderObjectIdentifiers(
            string guid,
            List<(long LocalId, int ClassId, bool IsMain, bool IsRepresentation, string ScriptGuid, long ScriptLocalId)> objects,
            FileType fileType,
            string filePath,
            bool representationsOnly)
        {
            if (objects == null || objects.Count == 0)
                return Array.Empty<ObjectIdentifier>();

            var mains = new List<ObjectIdentifier>(1);
            var others = new List<ObjectIdentifier>(objects.Count);
            for (int i = 0; i < objects.Count; i++)
            {
                var obj = objects[i];
                if (representationsOnly && !obj.IsRepresentation && !obj.IsMain)
                    continue;
                var id = ObjectIdentifier.Of(guid, obj.LocalId, fileType, filePath ?? "");
                if (obj.IsMain)
                    mains.Add(id);
                else
                    others.Add(id);
            }

            if (mains.Count == 0 && others.Count == 0)
                return new[] { ObjectIdentifier.Of(guid, objects[0].LocalId, fileType, filePath ?? "") };

            mains.Sort();
            others.Sort();
            if (mains.Count == 0)
                return others.ToArray();

            var ordered = new ObjectIdentifier[mains.Count + others.Count];
            mains.CopyTo(ordered, 0);
            others.CopyTo(ordered, mains.Count);
            return ordered;
        }

        public static ObjectIdentifier[] GetPlayerObjectIdentifiersInAsset(GUID asset, BuildTarget target)
        {
            var guid = asset.ToString();
            var inspected = InspectAssetByGuid(guid);
            if (inspected != null && inspected.Objects.Count > 0)
                return OrderObjectIdentifiers(guid, inspected.Objects, inspected.FileType, "", representationsOnly: false);

            var result = new List<ObjectIdentifier>();
            try
            {
                foreach (var o in AssetDatabaseRuntime.LoadAll(guid))
                    if (o != null && AssetDatabaseRuntime.TryGetLocation(o, out _, out var local))
                        result.Add(ObjectIdentifier.Of(guid, local));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: the objects of asset {guid}: {e.Message}");
            }
            result.Sort();
            return result.ToArray();
        }

        public static ObjectIdentifier[] GetPlayerAssetRepresentations(GUID asset, BuildTarget target)
        {
            var guid = asset.ToString();
            var inspected = InspectAssetByGuid(guid);
            if (inspected != null && inspected.Objects.Count > 0)
                return OrderObjectIdentifiers(guid, inspected.Objects, inspected.FileType, "", representationsOnly: true);
            return GetPlayerObjectIdentifiersInAsset(asset, target);
        }

        public static ObjectIdentifier[] GetPlayerObjectIdentifiersInSerializedFile(string filePath, BuildTarget target)
        {
            var inspected = InspectAssetByPath(filePath, isScene: false);
            if (inspected == null || inspected.Objects.Count == 0) return Array.Empty<ObjectIdentifier>();
            return OrderObjectIdentifiers(inspected.Guid, inspected.Objects, FileType.SerializedAssetType, filePath ?? "", representationsOnly: false);
        }

        public static ObjectIdentifier[] GetPlayerDependenciesForObject(ObjectIdentifier objectID, BuildTarget target, TypeDB typeDB) =>
            GetPlayerDependenciesForObjects(new[] { objectID }, target, typeDB, DependencyType.DefaultDependencies);

        public static ObjectIdentifier[] GetPlayerDependenciesForObject(ObjectIdentifier objectID, BuildTarget target, TypeDB typeDB, DependencyType mode) =>
            GetPlayerDependenciesForObjects(new[] { objectID }, target, typeDB, mode);

        public static ObjectIdentifier[] GetPlayerDependenciesForObject(Object targetObject, BuildTarget target, TypeDB typeDB) =>
            GetPlayerDependenciesForObject(targetObject, target, typeDB, DependencyType.DefaultDependencies);

        public static ObjectIdentifier[] GetPlayerDependenciesForObject(Object targetObject, BuildTarget target, TypeDB typeDB, DependencyType mode)
        {
            if (targetObject == null || !ObjectIdentifier.TryGetObjectIdentifier(targetObject, out var id))
                return Array.Empty<ObjectIdentifier>();
            return GetPlayerDependenciesForObjects(new[] { id }, target, typeDB, mode);
        }

        public static ObjectIdentifier[] GetPlayerDependenciesForObjects(Object[] objects, BuildTarget target, TypeDB typeDB) =>
            GetPlayerDependenciesForObjects(objects, target, typeDB, DependencyType.DefaultDependencies);

        public static ObjectIdentifier[] GetPlayerDependenciesForObjects(Object[] objects, BuildTarget target, TypeDB typeDB, DependencyType mode)
        {
            if (objects == null || objects.Length == 0) return Array.Empty<ObjectIdentifier>();
            var ids = new List<ObjectIdentifier>(objects.Length);
            foreach (var o in objects)
                if (o != null && ObjectIdentifier.TryGetObjectIdentifier(o, out var id))
                    ids.Add(id);
            return GetPlayerDependenciesForObjects(ids.ToArray(), target, typeDB, mode);
        }

        public static ObjectIdentifier[] GetPlayerDependenciesForObjects(ObjectIdentifier[] objectIDs, BuildTarget target, TypeDB typeDB) =>
            GetPlayerDependenciesForObjects(objectIDs, target, typeDB, DependencyType.DefaultDependencies);

        public static ObjectIdentifier[] GetPlayerDependenciesForObjects(ObjectIdentifier[] objectIDs, BuildTarget target, TypeDB typeDB, DependencyType mode)
        {
            if (objectIDs == null || objectIDs.Length == 0) return Array.Empty<ObjectIdentifier>();
            bool recursive = (mode & DependencyType.RecursiveOperation) != 0;
            bool wantValid = (mode & DependencyType.ValidReferences) != 0;
            bool wantMissing = (mode & DependencyType.MissingReferences) != 0;
            bool validOnly = wantValid && !wantMissing;
            bool missingOnly = wantMissing && !wantValid;
            var roots = new HashSet<ObjectIdentifier>(objectIDs);
            var visited = new HashSet<ObjectIdentifier>(objectIDs);
            var queue = new Queue<ObjectIdentifier>(objectIDs);
            var deps = new HashSet<ObjectIdentifier>();

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                var curGuid = cur.m_GUID.ToString();
                var inspected = InspectAssetByGuid(curGuid);
                if (inspected == null) continue;
                if (!inspected.RefsBySource.TryGetValue(cur.m_LocalIdentifierInFile, out var refs))
                    continue;

                for (int i = 0; i < refs.Count; i++)
                {
                    var (tGuid, tId) = refs[i];
                    if (string.IsNullOrEmpty(tGuid) || tId == 0) continue;
                    bool isBuiltin = string.Equals(tGuid, BuiltinExtraGuid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(tGuid, BuiltinDefaultGuid, StringComparison.OrdinalIgnoreCase);
                    if (validOnly || missingOnly)
                    {
                        bool exists = isBuiltin;
                        if (!exists)
                        {
                            var targetInspected = InspectAssetByGuid(tGuid);
                            exists = targetInspected != null && targetInspected.Objects.Count > 0;
                        }
                        if (validOnly && !exists) continue;
                        if (missingOnly)
                        {
                            var candidateId = MakeObjectIdentifier(tGuid, tId);
                            if (!exists)
                            {
                                if (!roots.Contains(candidateId))
                                    deps.Add(candidateId);
                            }
                            else if (recursive && visited.Add(candidateId))
                            {
                                queue.Enqueue(candidateId);
                            }
                            continue;
                        }
                    }
                    var depId = MakeObjectIdentifier(tGuid, tId);
                    if (roots.Contains(depId)) continue;
                    if (deps.Add(depId) && recursive && visited.Add(depId))
                        queue.Enqueue(depId);
                }
            }

            var result = new ObjectIdentifier[deps.Count];
            deps.CopyTo(result);
            Array.Sort(result);
            return result;
        }

        static ObjectIdentifier MakeObjectIdentifier(string guid, long localId)
        {
            if (string.Equals(guid, BuiltinExtraGuid, StringComparison.OrdinalIgnoreCase))
                return ObjectIdentifier.Of(BuiltinExtraGuid, localId, FileType.NonAssetType, "Resources/unity_builtin_extra");
            if (string.Equals(guid, BuiltinDefaultGuid, StringComparison.OrdinalIgnoreCase))
                return ObjectIdentifier.Of(BuiltinDefaultGuid, localId, FileType.NonAssetType, "Library/unity default resources");
            var inspected = InspectAssetByGuid(guid);
            if (inspected != null && inspected.FileType != FileType.NonAssetType)
                return ObjectIdentifier.Of(guid, localId, inspected.FileType);
            return ObjectIdentifier.Of(guid, localId);
        }

        public static SceneDependencyInfo CalculatePlayerDependenciesForScene(string scenePath, BuildSettings settings, BuildUsageTagSet usageSet) =>
            CalculatePlayerDependenciesForScene(scenePath, settings, usageSet, null, DependencyType.DefaultDependencies);

        public static SceneDependencyInfo CalculatePlayerDependenciesForScene(string scenePath, BuildSettings settings, BuildUsageTagSet usageSet, BuildUsageCache usageCache) =>
            CalculatePlayerDependenciesForScene(scenePath, settings, usageSet, usageCache, DependencyType.DefaultDependencies);

        public static SceneDependencyInfo CalculatePlayerDependenciesForScene(
            string scenePath,
            BuildSettings settings,
            BuildUsageTagSet usageSet,
            BuildUsageCache usageCache,
            DependencyType mode)
        {
            var inspected = InspectAssetByPath(scenePath, isScene: true);
            var direct = new List<ObjectIdentifier>();
            var directSet = new HashSet<ObjectIdentifier>();
            var sceneGuid = inspected?.Guid ?? "";
            if (inspected != null)
            {
                foreach (var (tGuid, tId) in inspected.AllRefs)
                {
                    if (string.IsNullOrEmpty(tGuid) || tId == 0) continue;
                    if (!string.IsNullOrEmpty(sceneGuid) && string.Equals(tGuid, sceneGuid, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var id = MakeObjectIdentifier(tGuid, tId);
                    if (directSet.Add(id))
                        direct.Add(id);
                }
            }

            ObjectIdentifier[] allRefs;
            if ((mode & DependencyType.RecursiveOperation) != 0 && direct.Count > 0)
            {
                var transitive = GetPlayerDependenciesForObjects(direct.ToArray(), settings.target, settings.typeDB, mode);
                foreach (var t in transitive) directSet.Add(t);
                allRefs = new ObjectIdentifier[directSet.Count];
                directSet.CopyTo(allRefs);
                Array.Sort(allRefs);
            }
            else
            {
                allRefs = direct.ToArray();
                Array.Sort(allRefs);
            }

            if (usageSet != null)
            {
                foreach (var r in allRefs)
                    usageSet.AddObject(r);
            }

            var types = new HashSet<Type>();
            foreach (var r in allRefs)
            {
                var t = GetTypeForObject(r);
                if (t != null) types.Add(t);
            }
            var typeArr = new Type[types.Count];
            types.CopyTo(typeArr);

            return new SceneDependencyInfo
            {
                m_Scene = scenePath ?? "",
                m_ReferencedObjects = allRefs,
                m_IncludedTypes = typeArr,
                m_GlobalUsage = default,
            };
        }

        [Obsolete("ContentBuildInterface.PrepareScene has been deprecated. Use ContentBuildInterface.CalculatePlayerDependenciesForScene instead")]
        public static SceneDependencyInfo PrepareScene(string scenePath, BuildSettings settings, BuildUsageTagSet usageSet, string outputFolder) =>
            CalculatePlayerDependenciesForScene(scenePath, settings, usageSet);

        [Obsolete("ContentBuildInterface.PrepareScene has been deprecated. Use ContentBuildInterface.CalculatePlayerDependenciesForScene instead")]
        public static SceneDependencyInfo PrepareScene(string scenePath, BuildSettings settings, BuildUsageTagSet usageSet, BuildUsageCache usageCache, string outputFolder) =>
            CalculatePlayerDependenciesForScene(scenePath, settings, usageSet, usageCache);

        public static GameManagerDependencyInfo CalculatePlayerDependenciesForGameManagers(BuildSettings settings, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet) =>
            CalculatePlayerDependenciesForGameManagers(settings, globalUsage, usageSet, null, DependencyType.DefaultDependencies);

        public static GameManagerDependencyInfo CalculatePlayerDependenciesForGameManagers(BuildSettings settings, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet, BuildUsageCache usageCache) =>
            CalculatePlayerDependenciesForGameManagers(settings, globalUsage, usageSet, usageCache, DependencyType.DefaultDependencies);

        public static GameManagerDependencyInfo CalculatePlayerDependenciesForGameManagers(BuildSettings settings, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet, BuildUsageCache usageCache, DependencyType mode) =>
            new GameManagerDependencyInfo
            {
                m_ManagerObjects = Array.Empty<ObjectIdentifier>(),
                m_ReferencedObjects = Array.Empty<ObjectIdentifier>(),
                m_IncludedTypes = Array.Empty<Type>(),
            };

        public static void CalculateBuildUsageTags(ObjectIdentifier[] objectIDs, ObjectIdentifier[] dependentObjectIDs, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet) =>
            CalculateBuildUsageTags(objectIDs, dependentObjectIDs, globalUsage, usageSet, null);

        public static void CalculateBuildUsageTags(ObjectIdentifier[] objectIDs, ObjectIdentifier[] dependentObjectIDs, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet, BuildUsageCache usageCache)
        {
            if (usageSet == null || objectIDs == null) return;
            foreach (var id in objectIDs)
                usageSet.AddObject(id);
        }

        public static Type GetTypeForObject(ObjectIdentifier objectID)
        {
            var guid = objectID.m_GUID.ToString();
            if (string.Equals(guid, BuiltinExtraGuid, StringComparison.OrdinalIgnoreCase)
                || string.Equals(guid, BuiltinDefaultGuid, StringComparison.OrdinalIgnoreCase))
            {
                var classes = string.Equals(guid, BuiltinExtraGuid, StringComparison.OrdinalIgnoreCase)
                    ? BuiltinObjects.ExtraClasses
                    : BuiltinObjects.DefaultClasses;
                if (classes.TryGetValue(objectID.m_LocalIdentifierInFile, out var classId))
                {
                    var builtinType = EngineTypes.ForClassId(classId, "", warn: false);
                    if (builtinType != null) return builtinType;
                }
                // Fallback when built-in resource tables are not populated (e.g. isolated tests).
                if (objectID.m_LocalIdentifierInFile < 1000) return typeof(Shader);
                if (objectID.m_LocalIdentifierInFile >= 10000 && objectID.m_LocalIdentifierInFile < 11000) return typeof(Material);
                return typeof(Object);
            }
            var inspected = InspectAssetByGuid(guid);
            if (inspected != null)
            {
                for (int i = 0; i < inspected.Objects.Count; i++)
                {
                    var obj = inspected.Objects[i];
                    if (obj.LocalId != objectID.m_LocalIdentifierInFile) continue;
                    if (obj.ClassId == 114)
                    {
                        if (!string.IsNullOrEmpty(obj.ScriptGuid))
                        {
                            long scriptFileId = obj.ScriptLocalId != 0 ? obj.ScriptLocalId : 11500000L;
                            var st = GameDomain.ResolveScript(obj.ScriptGuid, scriptFileId);
                            if (st != null) return st;
                        }
                        return typeof(MonoBehaviour);
                    }
                    if (obj.ClassId == 1) return typeof(GameObject);
                    if (obj.ClassId == 2) return typeof(Component);
                    if (obj.ClassId == 4) return typeof(Transform);
                    if (obj.ClassId == 8) return typeof(Behaviour);
                    if (obj.ClassId == 25) return typeof(Renderer);
                    if (obj.ClassId == 115) return typeof(MonoScript);
                    if (obj.ClassId == 142) return typeof(AssetBundle);
                    if (obj.ClassId == 224) return typeof(RectTransform);
                    if (obj.ClassId == 1029) return typeof(DefaultAsset);
                    if (obj.ClassId == 1032) return typeof(SceneAsset);
                    var et = EngineTypes.ForClassId(obj.ClassId, "", warn: false);
                    if (et != null) return et;
                    return typeof(Object);
                }
                if (GameDomain.ResolveScript(guid, objectID.m_LocalIdentifierInFile) != null)
                    return typeof(MonoScript);
                // Known asset (or missing GUID) inspected in Rust: avoid eagerly instantiating full
                // prefabs during SBP dependency calculation; fall back to typeof(Object).
                return typeof(Object);
            }
            return ObjectIdentifier.ToObject(objectID)?.GetType() ?? typeof(Object);
        }

        public static Type[] GetTypeForObjects(ObjectIdentifier[] objectIDs)
        {
            if (objectIDs == null) throw new ArgumentNullException(nameof(objectIDs));
            var types = new Type[objectIDs.Length];
            for (int i = 0; i < objectIDs.Length; i++)
                types[i] = GetTypeForObject(objectIDs[i]) ?? typeof(Object);
            return types;
        }

        public static Type[] GetTypesForObject(ObjectIdentifier objectID) =>
            new[] { GetTypeForObject(objectID) ?? typeof(Object) };

        public static Hash128 CalculatePlayerSerializationHashForType(Type type, TypeDB typeDB)
        {
            if (type == null) return default;
            if (typeDB != null && typeDB.TryGetTypeSignature(type, out var playerSig))
                return Hash128.Compute(playerSig);
            var sb = new StringBuilder(type.AssemblyQualifiedName ?? type.FullName ?? type.Name);
            if (typeDB != null) sb.Append('|').Append(typeDB.GetHash128().ToString());
            try
            {
                foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (f.IsPublic || f.IsDefined(typeof(SerializeField), true) || f.IsDefined(typeof(SerializeReference), true))
                        sb.Append(';').Append(f.Name).Append(':').Append(f.FieldType.FullName);
                }
            }
            catch { }
            return Hash128.Compute(sb.ToString());
        }

        [Unbound.EditorFaithful("profile capture is a no-op outside interactive Editor profiling")]
        public static void StartProfileCapture(ProfileCaptureOptions options) { }

        [Unbound.EditorFaithful("profile capture returns no events outside interactive Editor profiling")]
        public static ContentBuildProfileEvent[] StopProfileCapture() => Array.Empty<ContentBuildProfileEvent>();

        internal static int s_BuildDepth;
        internal static bool IsBuildInProgress() =>
            s_BuildDepth > 0 || BuildPipeline.s_IsBuildingPlayer || BuildPipeline.s_InBuildPlayerCall;

        static Dictionary<string, (string Name, string ClassName, string Namespace, string AssemblyName)> CollectScriptMetadata(
            WriteCommand writeCommand,
            BuildReferenceMap referenceMap)
        {
            var map = new Dictionary<string, (string, string, string, string)>(StringComparer.OrdinalIgnoreCase);
            foreach (var desc in GameDomain.Descriptions)
            {
                if (desc == null) continue;
                string asmName = desc.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    ? desc.Name
                    : desc.Name + ".dll";
                if (!string.IsNullOrEmpty(desc.PluginGuid))
                {
                    string pg = desc.PluginGuid.ToLowerInvariant();
                    var pluginAssets = GameDomain.PluginScriptAssets(pg);
                    if (pluginAssets != null)
                    {
                        foreach (var (fid, type) in pluginAssets)
                        {
                            if (type == null) continue;
                            string key = $"{pg}:{fid}";
                            if (!map.ContainsKey(key))
                            {
                                string resolvedAsm = type.Assembly?.GetName().Name;
                                string finalAsm = !string.IsNullOrEmpty(resolvedAsm) ? resolvedAsm + ".dll" : asmName;
                                map[key] = (type.Name, type.Name, type.Namespace ?? "", finalAsm);
                            }
                        }
                    }
                }
                foreach (var sc in desc.Scripts)
                {
                    if (string.IsNullOrEmpty(sc.Guid)) continue;
                    string g = sc.Guid.ToLowerInvariant();
                    if (!map.ContainsKey(g))
                    {
                        var resolved = GameDomain.ResolveScript(g, 11500000);
                        string className = resolved?.Name ?? sc.ClassName ?? "";
                        string ns = resolved != null ? (resolved.Namespace ?? "") : (sc.Namespace ?? "");
                        string resolvedAsm = resolved?.Assembly?.GetName().Name;
                        string finalAsm = !string.IsNullOrEmpty(resolvedAsm) ? resolvedAsm + ".dll" : asmName;
                        string name = string.IsNullOrEmpty(sc.FileName) ? className : sc.FileName;
                        map[g] = (name, className, ns, finalAsm);
                    }
                }
            }

            void EnsureScriptEntry(ObjectIdentifier oid)
            {
                string g = oid.m_GUID.ToString().ToLowerInvariant();
                if (string.IsNullOrEmpty(g) || g == "00000000000000000000000000000000") return;
                long fid = oid.m_LocalIdentifierInFile;
                string key = fid == 11500000 ? g : $"{g}:{fid}";
                if (map.ContainsKey(key)) return;
                var resolved = GameDomain.ResolveScript(g, fid);
                if (resolved == null) return;
                string asm = resolved.Assembly?.GetName().Name;
                string finalAsm = string.IsNullOrEmpty(asm) ? "" : asm + ".dll";
                map[key] = (resolved.Name, resolved.Name, resolved.Namespace ?? "", finalAsm);
            }

            if (writeCommand?.serializeObjects != null)
            {
                foreach (var s in writeCommand.serializeObjects)
                    if (s != null) EnsureScriptEntry(s.m_SerializationObject);
            }
            if (referenceMap != null)
            {
                foreach (var kv in referenceMap.Entries)
                    EnsureScriptEntry(kv.Key);
            }
            return map;
        }

        public static WriteResult WriteSerializedFile(string outputFolder, WriteParameters parameters) =>
            WriteSerializedCore(
                outputFolder,
                parameters.writeCommand,
                parameters.settings,
                parameters.referenceMap,
                parameters.bundleInfo,
                sceneBundleInfo: null,
                scenePath: null);

        [Obsolete("ContentBuildInterface.WriteSerializedFile has been deprecated. Use ContentBuildInterface.WriteSerializedFile instead")]
        public static WriteResult WriteSerializedFile(string outputFolder, WriteCommand writeCommand, BuildSettings settings, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet, BuildReferenceMap referenceMap) =>
            WriteSerializedCore(outputFolder, writeCommand, settings, referenceMap, null, null, null);

        [Obsolete("ContentBuildInterface.WriteSerializedFile has been deprecated. Use ContentBuildInterface.WriteSerializedFile instead")]
        public static WriteResult WriteSerializedFile(string outputFolder, WriteCommand writeCommand, BuildSettings settings, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet, BuildReferenceMap referenceMap, AssetBundleInfo bundleInfo) =>
            WriteSerializedCore(outputFolder, writeCommand, settings, referenceMap, bundleInfo, null, null);

        public static WriteResult WriteSceneSerializedFile(string outputFolder, WriteSceneParameters parameters) =>
            WriteSerializedCore(
                outputFolder,
                parameters.writeCommand,
                parameters.settings,
                parameters.referenceMap,
                bundleInfo: null,
                sceneBundleInfo: parameters.sceneBundleInfo,
                scenePath: parameters.scenePath);

        [Obsolete("ContentBuildInterface.WriteSceneSerializedFile has been deprecated. Use ContentBuildInterface.WriteSceneSerializedFile instead")]
        public static WriteResult WriteSceneSerializedFile(string outputFolder, string scenePath, string processedScene, WriteCommand writeCommand, BuildSettings settings, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet, BuildReferenceMap referenceMap) =>
            WriteSerializedCore(outputFolder, writeCommand, settings, referenceMap, null, null, scenePath);

        [Obsolete("ContentBuildInterface.WriteSceneSerializedFile has been deprecated. Use ContentBuildInterface.WriteSceneSerializedFile with WriteParameters instead")]
        public static WriteResult WriteSceneSerializedFile(string outputFolder, string scenePath, string processedScene, WriteCommand writeCommand, BuildSettings settings, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet, BuildReferenceMap referenceMap, PreloadInfo preloadInfo) =>
            WriteSerializedCore(outputFolder, writeCommand, settings, referenceMap, null, null, scenePath);

        [Obsolete("ContentBuildInterface.WriteSceneSerializedFile has been deprecated. Use ContentBuildInterface.WriteSceneSerializedFile with WriteSceneParameters instead")]
        public static WriteResult WriteSceneSerializedFile(string outputFolder, string scenePath, string processedScene, WriteCommand writeCommand, BuildSettings settings, BuildUsageTagGlobal globalUsage, BuildUsageTagSet usageSet, BuildReferenceMap referenceMap, PreloadInfo preloadInfo, SceneBundleInfo sceneBundleInfo) =>
            WriteSerializedCore(outputFolder, writeCommand, settings, referenceMap, null, sceneBundleInfo, scenePath);

        static WriteResult WriteSerializedCore(
            string outputFolder,
            WriteCommand writeCommand,
            BuildSettings settings,
            BuildReferenceMap referenceMap,
            AssetBundleInfo bundleInfo,
            SceneBundleInfo sceneBundleInfo,
            string scenePath)
        {
            if (writeCommand == null) throw new ArgumentNullException(nameof(writeCommand));
            if (string.IsNullOrEmpty(outputFolder)) throw new ArgumentNullException(nameof(outputFolder));

            s_BuildDepth++;
            try
            {
                return WriteSerializedCoreBody(outputFolder, writeCommand, settings, referenceMap, bundleInfo, sceneBundleInfo, scenePath);
            }
            finally
            {
                s_BuildDepth--;
            }
        }

        static WriteResult WriteSerializedCoreBody(
            string outputFolder,
            WriteCommand writeCommand,
            BuildSettings settings,
            BuildReferenceMap referenceMap,
            AssetBundleInfo bundleInfo,
            SceneBundleInfo sceneBundleInfo,
            string scenePath)
        {
            Directory.CreateDirectory(outputFolder);
            string fileName = string.IsNullOrEmpty(writeCommand.fileName)
                ? Path.GetFileName(writeCommand.internalName ?? "CAB-0")
                : writeCommand.fileName;
            string internalName = string.IsNullOrEmpty(writeCommand.internalName)
                ? fileName
                : writeCommand.internalName;

            var localIndexMap = new Dictionary<ObjectIdentifier, long>();
            var includedTypes = new HashSet<Type>();
            var serObjsPayload = new List<object>();
            if (writeCommand.serializeObjects != null)
            {
                foreach (var s in writeCommand.serializeObjects)
                {
                    if (s == null) continue;
                    var oid = s.m_SerializationObject;
                    localIndexMap[oid] = s.m_SerializationIndex;
                    var t = GetTypeForObject(oid);
                    if (t != null) includedTypes.Add(t);
                    serObjsPayload.Add(new
                    {
                        guid = oid.m_GUID.ToString(),
                        localId = oid.m_LocalIdentifierInFile,
                        fileType = (int)oid.m_FileType,
                        filePath = oid.m_FilePath ?? "",
                        serializationIndex = s.m_SerializationIndex,
                    });
                }
            }

            var refMapPayload = new List<object>();
            if (referenceMap != null)
            {
                foreach (var kv in referenceMap.Entries)
                {
                    refMapPayload.Add(new
                    {
                        guid = kv.Key.m_GUID.ToString(),
                        localId = kv.Key.m_LocalIdentifierInFile,
                        filePath = kv.Key.m_FilePath ?? "",
                        internalFileName = kv.Value.InternalFileName,
                        serializationIndex = kv.Value.SerializationIndex,
                    });
                }
            }

            object bundleInfoPayload = null;
            if (bundleInfo != null)
            {
                var assetsPayload = new List<object>();
                if (bundleInfo.bundleAssets != null)
                {
                    foreach (var a in bundleInfo.bundleAssets)
                    {
                        if (a == null) continue;
                        var incIndices = new List<long>();
                        var allIncludedIndices = new List<long>();
                        var includedByKey = new Dictionary<(GUID Guid, long LocalId), List<long>>();
                        var preloadIndices = new List<long>();
                        var preloadSeen = new HashSet<long>();
                        if (a.includedObjects != null)
                        {
                            foreach (var oid in a.includedObjects)
                            {
                                if (localIndexMap.TryGetValue(oid, out var idx))
                                {
                                    allIncludedIndices.Add(idx);
                                    var key = (oid.m_GUID, oid.m_LocalIdentifierInFile);
                                    if (!includedByKey.TryGetValue(key, out var list))
                                    {
                                        list = new List<long>(1);
                                        includedByKey[key] = list;
                                    }
                                    list.Add(idx);
                                    if (preloadSeen.Add(idx)) preloadIndices.Add(idx);
                                }
                            }
                        }
                        if (a.asset != default)
                        {
                            var assetGuid = a.asset.ToString();
                            var inspected = InspectAssetByGuid(assetGuid);
                            if (inspected != null && inspected.Objects.Count > 0)
                            {
                                var reps = OrderObjectIdentifiers(assetGuid, inspected.Objects, inspected.FileType, "", representationsOnly: true);
                                var incSeen = new HashSet<long>();
                                for (int i = 0; i < reps.Length; i++)
                                {
                                    var rep = reps[i];
                                    if (includedByKey.TryGetValue((rep.m_GUID, rep.m_LocalIdentifierInFile), out var matched))
                                    {
                                        for (int m = 0; m < matched.Count; m++)
                                        {
                                            if (incSeen.Add(matched[m]))
                                                incIndices.Add(matched[m]);
                                        }
                                    }
                                }
                            }
                        }
                        if (incIndices.Count == 0)
                            incIndices.AddRange(allIncludedIndices);
                        if (a.referencedObjects != null)
                        {
                            foreach (var oid in a.referencedObjects)
                            {
                                if (localIndexMap.TryGetValue(oid, out var idx) && preloadSeen.Add(idx))
                                    preloadIndices.Add(idx);
                            }
                        }
                        assetsPayload.Add(new
                        {
                            address = a.address ?? "",
                            includedIndices = incIndices,
                            preloadIndices = preloadIndices,
                        });
                    }
                }
                bundleInfoPayload = new
                {
                    bundleName = bundleInfo.bundleName ?? "",
                    isSceneBundle = false,
                    assets = assetsPayload,
                };
            }
            else if (sceneBundleInfo != null)
            {
                var scenesPayload = new List<object>();
                if (sceneBundleInfo.bundleScenes != null)
                {
                    foreach (var sc in sceneBundleInfo.bundleScenes)
                    {
                        if (sc == null) continue;
                        scenesPayload.Add(new
                        {
                            address = sc.address ?? "",
                            internalName = sc.internalName ?? "",
                            includedIndices = Array.Empty<long>(),
                            preloadIndices = Array.Empty<long>(),
                        });
                    }
                }
                bundleInfoPayload = new
                {
                    bundleName = sceneBundleInfo.bundleName ?? "",
                    isSceneBundle = true,
                    assets = scenesPayload,
                };
            }

            var scriptsPayload = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in CollectScriptMetadata(writeCommand, referenceMap))
            {
                scriptsPayload[kv.Key] = new
                {
                    name = kv.Value.Name,
                    className = kv.Value.ClassName,
                    @namespace = kv.Value.Namespace,
                    assemblyName = kv.Value.AssemblyName,
                };
            }

            var scriptedAssetsPayload = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (writeCommand.serializeObjects != null)
            {
                var checkedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in writeCommand.serializeObjects)
                {
                    if (s == null) continue;
                    string g = s.m_SerializationObject.m_GUID.ToString().ToLowerInvariant();
                    if (string.IsNullOrEmpty(g) || !checkedGuids.Add(g)) continue;
                    var inspected = InspectAssetByGuid(g);
                    if (inspected != null && !string.IsNullOrEmpty(inspected.ScriptedYaml))
                        scriptedAssetsPayload[g] = inspected.ScriptedYaml;
                }
            }

            string unityVersion = string.IsNullOrEmpty(ProjectInfo.UnityVersion)
                ? Application.unityVersion
                : ProjectInfo.UnityVersion;
            bool stripUnityVersion = (settings.buildFlags & ContentBuildFlags.StripUnityVersion) != 0;

            var reqJson = JsonSerializer.Serialize(new
            {
                outputFolder = Path.GetFullPath(outputFolder),
                fileName,
                internalName,
                unityVersion,
                targetPlatform = (int)settings.target,
                stripUnityVersion,
                scenePath,
                serializeObjects = serObjsPayload,
                referenceMap = refMapPayload,
                bundleInfo = bundleInfoPayload,
                scripts = scriptsPayload,
                scriptedAssets = scriptedAssetsPayload,
            });

            var rawResp = Native.Call("content-build-write-serialized", reqJson);
            using var respDoc = JsonDocument.Parse(rawResp);
            var root = respDoc.RootElement;

            var resourceFiles = new List<ResourceFile>();
            if (root.TryGetProperty("resourceFiles", out var rfEl))
            {
                foreach (var rf in rfEl.EnumerateArray())
                {
                    resourceFiles.Add(new ResourceFile
                    {
                        m_FileName = rf.GetProperty("fileName").GetString() ?? "",
                        m_FileAlias = rf.GetProperty("fileAlias").GetString() ?? "",
                        m_SerializedFile = rf.GetProperty("serializedFile").GetBoolean(),
                    });
                }
            }

            var serializedObjects = new List<ObjectSerializedInfo>();
            if (root.TryGetProperty("serializedObjects", out var soEl))
            {
                foreach (var so in soEl.EnumerateArray())
                {
                    var oid = ObjectIdentifier.Of(
                        so.GetProperty("guid").GetString() ?? "",
                        so.GetProperty("localId").GetInt64(),
                        (FileType)so.GetProperty("fileType").GetInt32(),
                        so.GetProperty("filePath").GetString() ?? "");
                    var loc = new SerializedLocation
                    {
                        m_FileName = so.GetProperty("fileName").GetString() ?? fileName,
                        m_Offset = so.GetProperty("offset").GetUInt64(),
                        m_Size = so.GetProperty("size").GetUInt64(),
                    };
                    serializedObjects.Add(new ObjectSerializedInfo
                    {
                        m_SerializedObject = oid,
                        m_Header = loc,
                        m_RawData = loc,
                    });
                }
            }

            var externals = new List<ExternalFileReference>();
            if (root.TryGetProperty("externalFileReferences", out var extEl))
            {
                foreach (var ex in extEl.EnumerateArray())
                {
                    externals.Add(new ExternalFileReference
                    {
                        m_filePath = ex.GetProperty("filePath").GetString() ?? "",
                        m_type = ex.GetProperty("type").GetInt32(),
                        m_guid = new GUID(ex.GetProperty("guid").GetString() ?? ""),
                    });
                }
            }

            var typeArr = new Type[includedTypes.Count];
            includedTypes.CopyTo(typeArr);

            return new WriteResult
            {
                m_SerializedObjects = serializedObjects.ToArray(),
                m_ResourceFiles = resourceFiles.ToArray(),
                m_IncludedTypes = typeArr,
                m_IncludedSerializeReferenceFQN = Array.Empty<string>(),
                m_ExternalFileReferences = externals.ToArray(),
            };
        }

        public static uint ArchiveAndCompress(ResourceFile[] resourceFiles, string outputBundlePath, UnityEngine.BuildCompression compression) =>
            ArchiveAndCompress(resourceFiles, outputBundlePath, compression, stripUnityVersion: false);

        public static uint ArchiveAndCompress(ResourceFile[] resourceFiles, string outputBundlePath, UnityEngine.BuildCompression compression, bool stripUnityVersion)
        {
            if (resourceFiles == null) throw new ArgumentNullException(nameof(resourceFiles));
            if (string.IsNullOrEmpty(outputBundlePath)) throw new ArgumentNullException(nameof(outputBundlePath));

            var filesPayload = new List<object>(resourceFiles.Length);
            foreach (var rf in resourceFiles)
            {
                filesPayload.Add(new
                {
                    fileName = rf.m_FileName ?? "",
                    fileAlias = rf.m_FileAlias ?? "",
                    serializedFile = rf.m_SerializedFile,
                });
            }

            string unityVersion = string.IsNullOrEmpty(ProjectInfo.UnityVersion)
                ? Application.unityVersion
                : ProjectInfo.UnityVersion;

            var reqJson = JsonSerializer.Serialize(new
            {
                outputPath = Path.GetFullPath(outputBundlePath),
                unityVersion,
                compressionType = (int)compression.compression,
                stripUnityVersion,
                files = filesPayload,
            });

            s_BuildDepth++;
            try
            {
                var rawResp = Native.Call("content-build-archive-bundle", reqJson);
                using var respDoc = JsonDocument.Parse(rawResp);
                return respDoc.RootElement.GetProperty("crc").GetUInt32();
            }
            finally
            {
                s_BuildDepth--;
            }
        }
    }
}
