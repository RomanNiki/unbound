using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// An AssetBundle the Editor built (UnityFS: uncompressed, LZ4 or LZMA): its archive stays open on
    /// the native side; its AssetBundle object lists its assets (by stored path) or scenes. The
    /// objects of its serialized files are made when an asset is first loaded, so references into
    /// bundles loaded after it (its dependencies) resolve, as in Unity.
    /// </summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] public partial class AssetBundle : Object
    {
        internal ulong m_NativeId;
        internal readonly List<string> m_Files = new List<string>();
        internal readonly List<(string Name, int PreloadIndex, int PreloadSize, long Asset)> m_Container = new List<(string, int, int, long)>();
        internal readonly List<long> m_PreloadTable = new List<long>();
        internal readonly List<bool> m_PreloadIsLocal = new List<bool>();
        internal string m_AssetFile;
        internal bool m_IsStreamedScene;
        /// <summary>The serialized <c>m_PathFlags</c>: which names find an asset (see <see cref="Lookup"/>).</summary>
        internal int m_PathFlags = PathFlagsAll;
        /// <summary>The AssetBundle cache version it was loaded from, in use until it unloads.</summary>
        internal BundleCaches.Version m_CacheVersion;
        internal readonly List<(string Path, string Key)> m_Scenes = new List<(string, string)>();
        internal readonly List<(string Path, string File)> m_SceneHashes = new List<(string, string)>();
        static readonly List<AssetBundle> s_Loaded = new List<AssetBundle>();

        public AssetBundle() { }

        public bool isStreamedSceneAssetBundle => m_IsStreamedScene;

        public static uint memoryBudgetKB { get; set; }

        public static IEnumerable<AssetBundle> GetAllLoadedAssetBundles() => s_Loaded.ToArray();

        internal static AssetBundle[] GetAllLoadedAssetBundles_Native() => s_Loaded.ToArray();

        public static void UnloadAllAssetBundles(bool unloadAllObjects)
        {
            foreach (var bundle in s_Loaded.ToArray()) bundle.Unload(unloadAllObjects);
        }

        // ------------------------------------------------------------ loading

        public static AssetBundle LoadFromFile(string path) => LoadFromFile(path, 0, 0);
        public static AssetBundle LoadFromFile(string path, uint crc) => LoadFromFile(path, crc, 0);
        public static AssetBundle LoadFromFile(string path, uint crc, ulong offset) => LoadFromFile_Internal(path, crc, offset);

        internal static AssetBundle LoadFromFile_Internal(string path, uint crc, ulong offset) =>
            LoadFromFile_Internal(path, crc, offset, async: false);

        internal static AssetBundle LoadFromFile_Internal(string path, uint crc, ulong offset, bool async)
        {
            long stageStart = StageProfile.BeginTimestamp();
            try
            {
                if (string.IsNullOrEmpty(path))
                {
                    LoadErrors.Unreadable($"Unable to open archive file: {path}", Path.GetFileName(path ?? ""));
                    return null;
                }
                if (ProjectInfo.IsAndroidPlayer
                    && !File.Exists(path)
                    && !string.IsNullOrEmpty(ProjectInfo.UnboundDirectoryPath)
                    && path.StartsWith(ProjectInfo.UnboundDirectoryPath, StringComparison.Ordinal))
                {
                    try
                    {
                        var encoded = JsonEncodedText.Encode(path);
                        Native.Call("ensure-asset", $"{{\"path\":\"{encoded}\"}}");
                    }
                    catch
                    {
                        // Fall through to File.Exists check below so standard Unity error messages run.
                    }
                }
                if (!File.Exists(path))
                {
                    LoadErrors.Unreadable($"Unable to open archive file: {path}", Path.GetFileName(path));
                    return null;
                }
                if (!LoadErrors.IsArchive(path, offset))
                {
                    LoadErrors.Unreadable($"Unable to read header from archive file: {path}", Path.GetFileName(path));
                    return null;
                }
                string escapedPath = JsonEncodedText.Encode(Path.GetFullPath(path)).ToString();
                return Open($"{{\"path\":\"{escapedPath}\",\"offset\":{offset},\"crc\":{crc}}}", path);
            }
            finally
            {
                if (stageStart != 0L)
                    StageProfile.EmitAssetBundleLoad(path, async, StageProfile.ElapsedMsSince(stageStart));
            }
        }

        public static AssetBundle LoadFromMemory(byte[] binary) => LoadFromMemory(binary, 0);
        public static AssetBundle LoadFromMemory(byte[] binary, uint crc) => LoadFromMemory_Internal(binary, crc);

        internal static AssetBundle LoadFromMemory_Internal(byte[] binary, uint crc) =>
            LoadFromMemory_Internal(binary, crc, async: false);

        internal static AssetBundle LoadFromMemory_Internal(byte[] binary, uint crc, bool async)
        {
            if (binary == null) return null;
            long stageStart = StageProfile.BeginTimestamp();
            try
            {
                if (!LoadErrors.IsArchive(binary))
                {
                    Debug.LogError($"Failed to decompress data for the AssetBundle '{LoadErrors.Memory}'.");
                    return null;
                }
                return OpenBytes(binary, crc, LoadErrors.Memory);
            }
            finally
            {
                if (stageStart != 0L)
                    StageProfile.EmitAssetBundleLoad(LoadErrors.Memory, async, StageProfile.ElapsedMsSince(stageStart));
            }
        }

        static AssetBundle OpenBytes(ReadOnlySpan<byte> binary, uint crc, string description)
        {
            if (Native.HasCallBinary)
                return OpenBinary($"{{\"crc\":{crc}}}", binary, description);
            return Open($"{{\"data\":\"{Convert.ToBase64String(binary)}\",\"crc\":{crc}}}", description);
        }

        public static AssetBundle LoadFromStream(Stream stream) => LoadFromStream(stream, 0, 0);
        public static AssetBundle LoadFromStream(Stream stream, uint crc) => LoadFromStream(stream, crc, 0);
        public static AssetBundle LoadFromStream(Stream stream, uint crc, uint managedReadBufferSize) => LoadFromStreamInternal(stream, crc, managedReadBufferSize);

        internal static void ValidateLoadFromStream(Stream stream)
        {
            // The release's reference assemblies pass the message as the parameter name here.
            if (stream == null) throw new ArgumentNullException("ManagedStream object must be non-null", nameof(stream));
            if (!stream.CanRead) throw new ArgumentException("ManagedStream object must be readable (stream.CanRead must return true)", nameof(stream));
            if (!stream.CanSeek) throw new ArgumentException("ManagedStream object must be seekable (stream.CanSeek must return true)", nameof(stream));
        }

        internal static AssetBundle LoadFromStreamInternal(Stream stream, uint crc, uint managedReadBufferSize) =>
            LoadFromStreamInternal(stream, crc, managedReadBufferSize, async: false);

        internal static AssetBundle LoadFromStreamInternal(Stream stream, uint crc, uint managedReadBufferSize, bool async)
        {
            ValidateLoadFromStream(stream);
            long stageStart = StageProfile.BeginTimestamp();
            try
            {
                int initialCapacity = 0;
                if (stream.CanSeek)
                {
                    long remaining = stream.Length - stream.Position;
                    if (remaining > 0 && remaining <= int.MaxValue)
                        initialCapacity = (int)remaining;
                }
                using var memory = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
                stream.CopyTo(memory);
                ReadOnlySpan<byte> binary = memory.TryGetBuffer(out var seg)
                    ? new ReadOnlySpan<byte>(seg.Array, seg.Offset, seg.Count)
                    : memory.ToArray();
                if (!LoadErrors.IsArchive(binary))
                {
                    // A stream is read as an archive file without a path.
                    LoadErrors.Unreadable("Unable to read header from archive file: ", LoadErrors.Stream);
                    return null;
                }
                return OpenBytes(binary, crc, LoadErrors.Stream);
            }
            finally
            {
                if (stageStart != 0L)
                    StageProfile.EmitAssetBundleLoad(LoadErrors.Stream, async, StageProfile.ElapsedMsSince(stageStart));
            }
        }

        /// <summary>The errors of a load that finds no archive, as the Unity 6000.0.71f1 Editor
        /// logs them (tests/projects/apierrors `bundle.*`): a file or a stream fails to read, with
        /// the bundle named after the file; bytes in memory fail to decompress.</summary>
        static class LoadErrors
        {
            internal const string Memory = "Memory";
            internal const string Stream = "IO.Stream";

            static readonly byte[][] s_Signatures =
                { "UnityFS\0"u8.ToArray(), "UnityWeb\0"u8.ToArray(), "UnityRaw\0"u8.ToArray(), "UnityArchive\0"u8.ToArray() };

            /// <summary>Whether the data starts with an archive signature; what follows is the
            /// native side's to read and report.</summary>
            internal static bool IsArchive(ReadOnlySpan<byte> head)
            {
                foreach (var signature in s_Signatures)
                    if (head.StartsWith(signature)) return true;
                return false;
            }

            internal static bool IsArchive(string path, ulong offset)
            {
                Span<byte> head = stackalloc byte[16];
                try
                {
                    using var file = File.OpenRead(path);
                    if (offset > (ulong)file.Length) return false;
                    file.Position = (long)offset;
                    return IsArchive(head[..file.Read(head)]);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
            }

            internal static void Unreadable(string error, string name)
            {
                Debug.LogError(error);
                Debug.LogError($"Failed to read data for the AssetBundle '{name}'.");
            }
        }

        public static AssetBundleCreateRequest LoadFromFileAsync(string path) => LoadFromFileAsync(path, 0, 0);
        public static AssetBundleCreateRequest LoadFromFileAsync(string path, uint crc) => LoadFromFileAsync(path, crc, 0);
        public static AssetBundleCreateRequest LoadFromFileAsync(string path, uint crc, ulong offset) => LoadFromFileAsync_Internal(path, crc, offset);
        internal static AssetBundleCreateRequest LoadFromFileAsync_Internal(string path, uint crc, ulong offset) => Request(LoadFromFile_Internal(path, crc, offset, async: true));

        public static AssetBundleCreateRequest LoadFromMemoryAsync(byte[] binary) => LoadFromMemoryAsync(binary, 0);
        public static AssetBundleCreateRequest LoadFromMemoryAsync(byte[] binary, uint crc) => LoadFromMemoryAsync_Internal(binary, crc);
        internal static AssetBundleCreateRequest LoadFromMemoryAsync_Internal(byte[] binary, uint crc) =>
            // No data makes no request (tests/projects/apierrors `bundle.load_memory_async_null_request`).
            binary == null ? null : Request(LoadFromMemory_Internal(binary, crc, async: true));

        public static AssetBundleCreateRequest LoadFromStreamAsync(Stream stream) => LoadFromStreamAsync(stream, 0, 0);
        public static AssetBundleCreateRequest LoadFromStreamAsync(Stream stream, uint crc) => LoadFromStreamAsync(stream, crc, 0);
        public static AssetBundleCreateRequest LoadFromStreamAsync(Stream stream, uint crc, uint managedReadBufferSize) => LoadFromStreamAsyncInternal(stream, crc, managedReadBufferSize);
        internal static AssetBundleCreateRequest LoadFromStreamAsyncInternal(Stream stream, uint crc, uint managedReadBufferSize) => Request(LoadFromStreamInternal(stream, crc, managedReadBufferSize, async: true));

        static AssetBundleCreateRequest Request(AssetBundle bundle)
        {
            var request = AsyncOperation.BindState(new AssetBundleCreateRequest(),
                new AssetBundleCreateRequestState { AssetBundle = bundle },
                completionProgress: bundle == null ? 0f : 1f);
            AsyncOperations.CompleteAsAssetLoad(request);
            return request;
        }

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Method CreateFromFile has been renamed to LoadFromFile (UnityUpgradable) -> LoadFromFile(*)", true)]
        public static AssetBundle CreateFromFile(string path) => LoadFromFile(path);

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Method CreateFromMemory has been renamed to LoadFromMemoryAsync (UnityUpgradable) -> LoadFromMemoryAsync(*)", true)]
        public static AssetBundleCreateRequest CreateFromMemory(byte[] binary) => LoadFromMemoryAsync(binary);

        [global::System.@ObsoleteAttribute("Method CreateFromMemoryImmediate has been renamed to LoadFromMemory (UnityUpgradable) -> LoadFromMemory(*)", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public static AssetBundle CreateFromMemoryImmediate(byte[] binary) => LoadFromMemory(binary);

        /// <summary>Opens an archive on the native side and reads its AssetBundle object. A nonzero
        /// `crc` in the request is checked there against the uncompressed content before the archive
        /// is registered; a mismatch is reported and gives null, like any other failure to open.</summary>
        static AssetBundle Open(string request, string description)
        {
            JsonElement info;
            try
            {
                info = JsonDocument.Parse(Native.Call("bundle-open", request)).RootElement;
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to read data for the AssetBundle '{description}'. ({e.Message})");
                return null;
            }
            return FromOpened(info, description, out _);
        }

        static AssetBundle OpenBinary(string request, ReadOnlySpan<byte> blob, string description)
        {
            JsonElement info;
            try
            {
                info = JsonDocument.Parse(Native.CallBinary("bundle-open", request, blob, out _)).RootElement;
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to read data for the AssetBundle '{description}'. ({e.Message})");
                return null;
            }
            return FromOpened(info, description, out _);
        }

        static bool HasSharedFile(List<string> a, List<string> b)
        {
            for (int i = 0; i < a.Count; i++)
                for (int j = 0; j < b.Count; j++)
                    if (string.Equals(a[i], b[j], StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>The AssetBundle of an archive the native side has opened (`bundle-open`'s
        /// answer). Null, with the reason logged and given in <paramref name="error"/>, when
        /// another bundle of the same files is loaded or its contents do not read; the archive is
        /// closed then.</summary>
        internal static AssetBundle FromOpened(JsonElement info, string description, out string error)
        {
            error = null;
            ulong id = info.GetProperty("id").GetUInt64();
            var files = new List<string>();
            foreach (var f in info.GetProperty("files").EnumerateArray())
                if (f.GetProperty("serialized").GetBoolean()) files.Add(f.GetProperty("path").GetString());
            // Another bundle of the same files is loaded: Unity refuses.
            foreach (var other in s_Loaded)
                if (HasSharedFile(other.m_Files, files))
                {
                    Native.Call("bundle-close", $"{{\"id\":{id}}}");
                    error = $"The AssetBundle '{description}' can't be loaded because another AssetBundle with the same files is already loaded.";
                    Debug.LogError(error);
                    return null;
                }
            AssetBundle bundle;
            using (Compat.SceneFileInstanceIdsMeasured ? ObjectRegistry.AsAssets() : default)
                bundle = new AssetBundle { m_NativeId = id, IsPersistentAsset = Compat.SceneFileInstanceIdsMeasured };
            bundle.m_Files.AddRange(files);
            try
            {
                bundle.ReadContents();
            }
            catch (Exception e)
            {
                bundle.m_Destroyed = true;
                ObjectRegistry.Unregister(bundle);
                Native.Call("bundle-close", $"{{\"id\":{id}}}");
                error = $"Failed to read the AssetBundle '{description}': {e.Message}";
                Debug.LogError(error);
                return null;
            }
            s_Loaded.Add(bundle);
            return bundle;
        }

        /// <summary>The AssetBundle object (the files' class 142 document): the container, the
        /// preload table, whether it holds scenes; the scripts the files name.</summary>
        void ReadContents()
        {
            var fileSet = new HashSet<string>(m_Files, StringComparer.OrdinalIgnoreCase);
            foreach (var file in m_Files)
            {
                // A built scene's documents load with the scene (its scripts are its shared assets').
                // Legacy BuildPipeline names scene files `BuildPlayer-<Name>`; Scriptable Build
                // Pipeline / Addressables names them `CAB-<hash>` alongside `CAB-<hash>.sharedAssets`.
                bool isScene = !file.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase)
                    && (file.StartsWith("BuildPlayer-", StringComparison.Ordinal)
                        || fileSet.Contains(file + ".sharedAssets"));
                if (isScene) continue;
                var documents = BundleFiles.HeaderDocuments(this, file);
                BundleFiles.RegisterScripts(file, documents);
                BundleFiles.Register(this, file, documents);
                foreach (var doc in documents)
                {
                    if (doc.ClassId != 142) continue;
                    var body = doc.Body;
                    m_AssetFile = file;
                    ReadContentsDocument(body);
                }
            }
            if (m_IsStreamedScene)
                PopulateStreamedScenes();
        }

        internal void PopulateStreamedScenes()
        {
            var mappedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (scenePath, sceneFile) in m_SceneHashes)
            {
                string actualFile = m_Files.FirstOrDefault(f => string.Equals(f, sceneFile, StringComparison.OrdinalIgnoreCase));
                if (actualFile == null) continue;
                m_Scenes.Add((scenePath, $"bundle:{m_NativeId}/{actualFile}"));
                mappedFiles.Add(actualFile);
            }
            foreach (var file in m_Files)
            {
                if (mappedFiles.Contains(file)) continue;
                if (!file.StartsWith("BuildPlayer-", StringComparison.Ordinal) || file.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase)) continue;
                string sceneName = file.Substring("BuildPlayer-".Length);
                string path = m_Container.Select(c => c.Name).FirstOrDefault(n => string.Equals(Path.GetFileNameWithoutExtension(n), sceneName, StringComparison.OrdinalIgnoreCase)) ?? sceneName;
                m_Scenes.Add((path, $"bundle:{m_NativeId}/{file}"));
            }
        }

        internal void ReadContentsDocument(YNode body)
        {
            m_Name = body.Str("m_Name");
            if (string.IsNullOrEmpty(m_Name)) m_Name = body.Str("m_AssetBundleName");
            m_IsStreamedScene = body.Bool("m_IsStreamedSceneAssetBundle");
            m_PathFlags = body.Get("m_PathFlags") != null ? body.Int("m_PathFlags") : PathFlagsAll;
            foreach (var p in body.Get("m_PreloadTable")?.Seq() ?? Array.Empty<YNode>())
            {
                m_PreloadTable.Add(p.Long("fileID"));
                m_PreloadIsLocal.Add(string.IsNullOrEmpty(p.Str("guid")));
            }
            foreach (var entry in body.Get("m_Container")?.Seq() ?? Array.Empty<YNode>())
            {
                var second = entry.Get("second");
                m_Container.Add((entry.Str("first"), second?.Int("preloadIndex") ?? 0, second?.Int("preloadSize") ?? 0, second?.Get("asset")?.Long("fileID") ?? 0));
            }
            foreach (var entry in body.Get("m_SceneHashes")?.Seq() ?? Array.Empty<YNode>())
            {
                var scenePath = entry.Str("first");
                var sceneFile = entry.Str("second");
                if (!string.IsNullOrEmpty(scenePath) && !string.IsNullOrEmpty(sceneFile))
                    m_SceneHashes.Add((scenePath, sceneFile));
            }
        }

        // ------------------------------------------------------------ assets

        Object Resolve(long fileId) => m_AssetFile == null || fileId == 0 ? null : BundleFiles.Load("bundle:" + m_AssetFile, fileId);

        // m_PathFlags bits: a name without '/' may be an asset's file name without its extension (1)
        // or with it (2); the name is lower-cased before it is compared (4), as BuildPipeline stores
        // lower-case paths. A bundle without the field (an older format, not measured) takes all three.
        const int PathFlagFileName = 1, PathFlagFileNameWithExtension = 2, PathFlagLowerCase = 4;
        const int PathFlagsAll = PathFlagFileName | PathFlagFileNameWithExtension | PathFlagLowerCase;

        /// <summary>The container entries a name finds, as Unity 6000.0.71f1 looks them up
        /// (tests/projects/bundlenames): backslashes read as '/', lower case when the bundle's names
        /// are, then the stored names compared exactly. Only when that finds none and the name has
        /// no '/', the entries whose file name (without, then with its extension) equals it.</summary>
        internal List<(string Name, int PreloadIndex, int PreloadSize, long Asset)> Lookup(string name)
        {
            var query = name.Replace('\\', '/');
            if ((m_PathFlags & PathFlagLowerCase) != 0) query = AsciiLower(query);
            var found = m_Container.FindAll(c => string.Equals(c.Name, query, StringComparison.Ordinal));
            if (found.Count > 0 || query.IndexOf('/') >= 0) return found;
            if ((m_PathFlags & PathFlagFileName) != 0)
                found = m_Container.FindAll(c => string.Equals(Path.GetFileNameWithoutExtension(FileName(c.Name)), query, StringComparison.Ordinal));
            if (found.Count == 0 && (m_PathFlags & PathFlagFileNameWithExtension) != 0)
                found = m_Container.FindAll(c => string.Equals(FileName(c.Name), query, StringComparison.Ordinal));
            return found;
        }

        static string FileName(string path) => path.Substring(path.LastIndexOf('/') + 1);

        /// <summary>Lower case for ASCII letters only, independently of the current culture; other
        /// characters stay (asset names: tests/projects/bundlenames; bundle names: manifestadapters).</summary>
        internal static char AsciiLower(char c) => c >= 'A' && c <= 'Z' ? (char)(c + ('a' - 'A')) : c;

        static string AsciiLower(string s)
        {
            int i = 0;
            while (i < s.Length && AsciiLower(s[i]) == s[i]) i++;
            if (i == s.Length) return s;
            var chars = s.ToCharArray();
            for (; i < chars.Length; i++) chars[i] = AsciiLower(chars[i]);
            return new string(chars);
        }

        static Object Typed(Object o, Type type)
        {
            if (o == null) return null;
            if (type == null || type.IsInstanceOfType(o)) return o;
            if (o is GameObject go && typeof(Component).IsAssignableFrom(type)) return go.GetComponent(type);
            return null;
        }

        void ThrowIfUnloaded()
        {
            if (m_NativeId == 0) throw new NullReferenceException("This AssetBundle has been unloaded.");
        }

        static void CheckName(string name)
        {
            if (name == null) throw new NullReferenceException("The input asset name cannot be null.");
            if (name.Length == 0) throw new ArgumentException("The input asset name cannot be empty.");
        }

        public bool Contains(string name) => Lookup(name).Count > 0;

        public Object LoadAsset(string name) => LoadAsset(name, typeof(Object));
        public T LoadAsset<T>(string name) where T : Object => (T)LoadAsset(name, typeof(T));

        void PreloadSubset((string Name, int PreloadIndex, int PreloadSize, long Asset) entry)
        {
            if (m_AssetFile == null || entry.Asset == 0) return;
            var ids = new List<long>(1 + Math.Max(0, entry.PreloadSize)) { entry.Asset };
            var seen = new HashSet<long> { entry.Asset };
            for (int i = entry.PreloadIndex; i < entry.PreloadIndex + entry.PreloadSize && i < m_PreloadTable.Count; i++)
            {
                long id = m_PreloadTable[i];
                if (id != 0 && (i >= m_PreloadIsLocal.Count || m_PreloadIsLocal[i]) && seen.Add(id))
                    ids.Add(id);
            }
            BundleFiles.LoadSubset("bundle:" + m_AssetFile, ids);
        }

        public Object LoadAsset(string name, Type type)
        {
            CheckName(name);
            if (type == null) throw new NullReferenceException("The input type cannot be null.");
            ThrowIfUnloaded();
            string fileGuid = m_AssetFile != null ? "bundle:" + m_AssetFile : null;
            foreach (var entry in Lookup(name))
            {
                if (fileGuid != null && BundleFiles.TryGetLoaded(fileGuid, entry.Asset, out var existing))
                {
                    var direct = Typed(existing, type);
                    if (direct != null) return direct;
                }
                PreloadSubset(entry);
                var found = Typed(Resolve(entry.Asset), type);
                if (found != null) return found;
                // A sub-asset of the entry (a texture's sprite).
                for (int i = entry.PreloadIndex; i < entry.PreloadIndex + entry.PreloadSize && i < m_PreloadTable.Count; i++)
                {
                    if (i < m_PreloadIsLocal.Count && !m_PreloadIsLocal[i]) continue;
                    found = Typed(Resolve(m_PreloadTable[i]), type);
                    if (found != null && found.m_Name == Resolve(entry.Asset)?.m_Name) return found;
                }
            }
            return null;
        }

        public Object[] LoadAssetWithSubAssets(string name) => LoadAssetWithSubAssets(name, typeof(Object));
        public T[] LoadAssetWithSubAssets<T>(string name) where T : Object => ConvertObjects<T>(LoadAssetWithSubAssets(name, typeof(T)));

        public Object[] LoadAssetWithSubAssets(string name, Type type) => LoadAssetWithSubAssets_Internal(name, type);

        internal Object[] LoadAssetWithSubAssets_Internal(string name, Type type)
        {
            CheckName(name);
            ThrowIfUnloaded();
            var result = new List<Object>();
            foreach (var entry in Lookup(name))
            {
                PreloadSubset(entry);
                var o = Typed(Resolve(entry.Asset), type);
                if (o != null && !result.Contains(o)) result.Add(o);
            }
            return result.ToArray();
        }

        internal static T[] ConvertObjects<T>(Object[] rawObjects) where T : Object
        {
            if (rawObjects == null) return null;
            var typed = new T[rawObjects.Length];
            for (int i = 0; i < typed.Length; i++) typed[i] = (T)rawObjects[i];
            return typed;
        }

        public Object[] LoadAllAssets() => LoadAllAssets(typeof(Object));
        public T[] LoadAllAssets<T>() where T : Object => ConvertObjects<T>(LoadAllAssets(typeof(T)));

        public Object[] LoadAllAssets(Type type)
        {
            if (type == null) throw new NullReferenceException("The input type cannot be null.");
            ThrowIfUnloaded();
            if (m_AssetFile != null && m_Container.Count > 1)
            {
                var allSeeds = new List<long>(m_Container.Count);
                var seen = new HashSet<long>();
                for (int i = 0; i < m_Container.Count; i++)
                {
                    long assetId = m_Container[i].Asset;
                    if (assetId != 0 && seen.Add(assetId)) allSeeds.Add(assetId);
                }
                if (allSeeds.Count > 0)
                    BundleFiles.LoadSubset("bundle:" + m_AssetFile, allSeeds);
            }
            var result = new List<Object>();
            foreach (var entry in m_Container)
            {
                var o = Typed(Resolve(entry.Asset), type);
                if (o != null && !result.Contains(o)) result.Add(o);
            }
            return result.ToArray();
        }

        public AssetBundleRequest LoadAssetAsync(string name) => LoadAssetAsync(name, typeof(Object));
        public AssetBundleRequest LoadAssetAsync<T>(string name) => LoadAssetAsync(name, typeof(T));
        public AssetBundleRequest LoadAssetAsync(string name, Type type) => AssetRequest(() => new[] { LoadAsset(name, type) });

        public AssetBundleRequest LoadAssetWithSubAssetsAsync(string name) => LoadAssetWithSubAssetsAsync(name, typeof(Object));
        public AssetBundleRequest LoadAssetWithSubAssetsAsync<T>(string name) => LoadAssetWithSubAssetsAsync(name, typeof(T));
        public AssetBundleRequest LoadAssetWithSubAssetsAsync(string name, Type type) => AssetRequest(() => LoadAssetWithSubAssets(name, type));

        public AssetBundleRequest LoadAllAssetsAsync() => LoadAllAssetsAsync(typeof(Object));
        public AssetBundleRequest LoadAllAssetsAsync<T>() => LoadAllAssetsAsync(typeof(T));
        public AssetBundleRequest LoadAllAssetsAsync(Type type) => AssetRequest(() => LoadAllAssets(type));

        static AssetBundleRequest AssetRequest(Func<Object[]> load)
        {
            var objects = load() ?? Array.Empty<Object>();
            var request = AsyncOperation.BindState(new AssetBundleRequest(),
                new AssetBundleRequestState { AllAssets = objects, Asset = objects.Length > 0 ? objects[0] : null });
            AsyncOperations.CompleteAsAssetLoad(request);
            return request;
        }

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Method Load has been deprecated. Script updater cannot update it as the loading behaviour has changed. Please use LoadAsset instead and check the documentation for details.", true)] [Unbound.EditorFaithful("obsolete: Unity's body answers null (bundles since 5.0 have no main asset)")]
        public Object Load(string name) => null;

        [global::System.@ObsoleteAttribute("Method Load has been deprecated. Script updater cannot update it as the loading behaviour has changed. Please use LoadAsset instead and check the documentation for details.", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [Unbound.EditorFaithful("obsolete: Unity's body answers null (bundles since 5.0 have no main asset)")]
        public Object Load<T>(string name) => null;

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Method LoadAll has been deprecated. Script updater cannot update it as the loading behaviour has changed. Please use LoadAllAssets instead and check the documentation for details.", true)] [Unbound.EditorFaithful("obsolete: Unity's body answers null (bundles since 5.0 have no main asset)")]
        public T[] LoadAll<T>() where T : Object => null;

        [global::System.@ObsoleteAttribute("Method LoadAll has been deprecated. Script updater cannot update it as the loading behaviour has changed. Please use LoadAllAssets instead and check the documentation for details.", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [Unbound.EditorFaithful("obsolete: Unity's body answers null (bundles since 5.0 have no main asset)")]
        public Object[] LoadAll() => null;

        [Obsolete("mainAsset has been made obsolete. Please use the new AssetBundle build system introduced in 5.0 and check BuildAssetBundles documentation for details.")]
        [Unbound.EditorFaithful("obsolete: Unity's body answers null (bundles since 5.0 have no main asset)")]
        public Object mainAsset => null;

        internal static Object returnMainAsset(AssetBundle bundle) => null;

        [global::System.@ObsoleteAttribute("This method is deprecated.Use GetAllAssetNames() instead.", false)]
        public string[] AllAssetNames() => GetAllAssetNames();

        public string[] GetAllAssetNames() => m_IsStreamedScene ? Array.Empty<string>() : m_Container.Select(c => c.Name).Distinct().ToArray();

        public string[] GetAllScenePaths() => m_IsStreamedScene ? m_Scenes.Select(s => s.Path).ToArray() : Array.Empty<string>();

        /// <summary>A loaded bundle's scene by name or path, as LoadScene accepts it: its path and the
        /// key its documents load by.</summary>
        internal static bool FindScene(string sceneName, out string path, out string key)
        {
            foreach (var bundle in s_Loaded)
                foreach (var (p, k) in bundle.m_Scenes)
                {
                    var withoutExtension = p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? p.Substring(0, p.Length - 6) : p;
                    if (string.Equals(p, sceneName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(withoutExtension, sceneName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Path.GetFileNameWithoutExtension(p), sceneName, StringComparison.OrdinalIgnoreCase)
                        || withoutExtension.EndsWith("/" + sceneName, StringComparison.OrdinalIgnoreCase))
                    {
                        path = p;
                        key = k;
                        return true;
                    }
                }
            path = key = null;
            return false;
        }

        // ------------------------------------------------------------ unloading

        public void Unload(bool unloadAllLoadedObjects)
        {
            if (m_NativeId == 0) return;
            s_Loaded.Remove(this);
            if (m_CacheVersion != null) BundleCaches.Release(m_CacheVersion);
            m_CacheVersion = null;
            foreach (var file in m_Files) BundleFiles.Unregister(file, unloadAllLoadedObjects);
            try { Native.Call("bundle-close", $"{{\"id\":{m_NativeId}}}"); }
            catch (Exception) { }
            m_NativeId = 0;
            DestroyImmediate(this, allowDestroyingAssets: true);
        }

        public AssetBundleUnloadOperation UnloadAsync(bool unloadAllLoadedObjects)
        {
            Unload(unloadAllLoadedObjects);
            var op = new AssetBundleUnloadOperation();
            AsyncOperations.CompleteNextFrame(op);
            return op;
        }

        public static AssetBundleRecompressOperation RecompressAssetBundleAsync(string inputPath, string outputPath, BuildCompression method, uint expectedCRC = 0, ThreadPriority priority = ThreadPriority.Low) =>
            RecompressAssetBundleAsync_Internal(inputPath, outputPath, method, expectedCRC, priority);

        internal static AssetBundleRecompressOperation RecompressAssetBundleAsync_Internal(string inputPath, string outputPath, BuildCompression method, uint expectedCRC, ThreadPriority priority)
        {
            Debug.LogWarning("Unbound: AssetBundle.RecompressAssetBundleAsync is not supported; the bundle is left as it is.");
            var op = AsyncOperation.BindState(new AssetBundleRecompressOperation(),
                new AssetBundleRecompressState { InputPath = inputPath, OutputPath = outputPath, Result = AssetBundleLoadResult.FailedWrite });
            AsyncOperations.CompleteNextFrame(op);
            return op;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public partial class AssetBundleCreateRequest : AsyncOperation
    {
        public AssetBundleCreateRequest() { }

        AssetBundleCreateRequest(IntPtr ptr) : base(ptr) { }

        internal new static partial class BindingsMarshaller
        {
            public static AssetBundleCreateRequest ConvertToManaged(IntPtr ptr) => new AssetBundleCreateRequest(ptr);
            public static IntPtr ConvertToNative(AssetBundleCreateRequest assetBundleCreateRequest) => assetBundleCreateRequest.m_Ptr;
        }

        public AssetBundle assetBundle
        {
            get
            {
                var state = RequireState<AssetBundleCreateRequestState>();
                if (state == null) return null;
                Complete();
                return state.AssetBundle;
            }
        }

        internal void DisableCompatibilityChecks() { }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public partial class AssetBundleRequest : ResourceRequest
    {
        public AssetBundleRequest() { }

        AssetBundleRequest(IntPtr ptr) : base(ptr) { }

        internal new static partial class BindingsMarshaller
        {
            public static AssetBundleRequest ConvertToManaged(IntPtr ptr) => new AssetBundleRequest(ptr);
            public static IntPtr ConvertToNative(AssetBundleRequest request) => request.m_Ptr;
        }

        protected override Object GetResult()
        {
            var state = RequireState<AssetBundleRequestState>();
            if (state == null) return null;
            Complete();
            return state.Asset;
        }

        public new Object asset => GetResult();

        public Object[] allAssets
        {
            get
            {
                var state = RequireState<AssetBundleRequestState>();
                if (state == null) return Array.Empty<Object>();
                Complete();
                return state.AllAssets ?? Array.Empty<Object>();
            }
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public partial class AssetBundleUnloadOperation : AsyncOperation
    {
        public AssetBundleUnloadOperation() { }

        AssetBundleUnloadOperation(IntPtr ptr) : base(ptr) { }

        internal new static partial class BindingsMarshaller
        {
            public static AssetBundleUnloadOperation ConvertToManaged(IntPtr ptr) => new AssetBundleUnloadOperation(ptr);
            public static IntPtr ConvertToNative(AssetBundleUnloadOperation assetBundleUnloadOperation) => assetBundleUnloadOperation.m_Ptr;
        }

        public void WaitForCompletion() { RequireOperation(); Complete(); }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public partial class AssetBundleRecompressOperation : AsyncOperation
    {
        public AssetBundleRecompressOperation() { }

        AssetBundleRecompressOperation(IntPtr ptr) : base(ptr) { }

        internal new static partial class BindingsMarshaller
        {
            public static AssetBundleRecompressOperation ConvertToManaged(IntPtr ptr) => new AssetBundleRecompressOperation(ptr);
            public static IntPtr ConvertToNative(AssetBundleRecompressOperation op) => op.m_Ptr;
        }

        public string humanReadableResult => (RequireState<AssetBundleRecompressState>()?.Result ?? default).ToString();
        public string inputPath => RequireState<AssetBundleRecompressState>()?.InputPath;
        public string outputPath => RequireState<AssetBundleRecompressState>()?.OutputPath;
        public AssetBundleLoadResult result => RequireState<AssetBundleRecompressState>()?.Result ?? default;
        public bool success => (RequireState<AssetBundleRecompressState>()?.Result ?? default) == AssetBundleLoadResult.Success;
    }

    /// <summary>A bundle build's manifest: the bundles, their hashes and dependencies.</summary>
    [ClassId(290)]
    public partial class AssetBundleManifest : Object
    {
        readonly SortedDictionary<int, string> m_Names = new SortedDictionary<int, string>();
        readonly Dictionary<int, (Hash128 Hash, int[] Dependencies)> m_Infos = new Dictionary<int, (Hash128, int[])>();
        readonly List<string> m_WithVariant = new List<string>();

        internal AssetBundleManifest() { }

        internal Object CloneObject()
        {
            // Runtime manifest clones use transient ownership, independently of source flags.
            var copy = new AssetBundleManifest { hideFlags = HideFlags.HideAndDontSave };
            foreach (var pair in m_Names) copy.m_Names.Add(pair.Key, pair.Value);
            foreach (var pair in m_Infos)
                copy.m_Infos.Add(pair.Key, (pair.Value.Hash, (int[])pair.Value.Dependencies.Clone()));
            copy.m_WithVariant.AddRange(m_WithVariant);
            return copy;
        }

        int IndexOf(string name)
        {
            foreach (var pair in m_Names)
                if (MatchesName(pair.Value, name)) return pair.Key;
            return -1;
        }

        // Bundle names use ASCII case folding, independently of the current culture.
        // Ownership and lookup controls: tests/projects/manifestadapters, Unity 6000.0.71f1.
        static bool MatchesName(string stored, string query)
        {
            if (query == null) return stored.Length == 0;
            if (stored.Length != query.Length) return false;
            for (int i = 0; i < stored.Length; i++)
                if (stored[i] != AssetBundle.AsciiLower(query[i])) return false;
            return true;
        }

        public string[] GetAllAssetBundles() => SortedNames(m_Names.Values);

        public string[] GetAllAssetBundlesWithVariant() => SortedNames(m_WithVariant);

        static string[] SortedNames(IEnumerable<string> values)
        {
            var result = values.ToArray();
            Array.Sort(result, StringComparer.Ordinal);
            return result;
        }

        public Hash128 GetAssetBundleHash(string assetBundleName) =>
            m_Infos.TryGetValue(IndexOf(assetBundleName), out var info) ? info.Hash : default;

        public string[] GetDirectDependencies(string assetBundleName) =>
            m_Infos.TryGetValue(IndexOf(assetBundleName), out var info) ? info.Dependencies.Select(d => m_Names.TryGetValue(d, out var n) ? n : "").ToArray() : Array.Empty<string>();

        public string[] GetAllDependencies(string assetBundleName)
        {
            var result = new List<string>();
            var pending = new Queue<int>();
            int root = IndexOf(assetBundleName);
            if (m_Infos.TryGetValue(root, out var start))
                foreach (var d in start.Dependencies) pending.Enqueue(d);
            while (pending.Count > 0)
            {
                int d = pending.Dequeue();
                if (!m_Names.TryGetValue(d, out var name) || result.Contains(name) || d == root) continue;
                result.Add(name);
                if (m_Infos.TryGetValue(d, out var info))
                    foreach (var next in info.Dependencies) pending.Enqueue(next);
            }
            return result.ToArray();
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            foreach (var pair in body.Get("AssetBundleNames")?.Seq() ?? Array.Empty<YNode>())
                m_Names[pair.Int("first")] = pair.Str("second");
            foreach (var name in body.Get("AssetBundlesWithVariant")?.Seq() ?? Array.Empty<YNode>())
                m_WithVariant.Add(name.AsString());
            foreach (var pair in body.Get("AssetBundleInfos")?.Seq() ?? Array.Empty<YNode>())
            {
                var info = pair.Get("second");
                var bytes = new byte[16];
                var hash = info?.Get("AssetBundleHash");
                for (int i = 0; i < 16; i++) bytes[i] = (byte)(hash?.Int($"bytes[{i}]") ?? 0);
                var dependencies = new List<int>();
                foreach (var d in info?.Get("AssetBundleDependencies")?.Seq() ?? Array.Empty<YNode>()) dependencies.Add(d.AsInt());
                m_Infos[pair.Int("first")] = (new Hash128(BitConverter.ToUInt32(bytes, 0), BitConverter.ToUInt32(bytes, 4), BitConverter.ToUInt32(bytes, 8), BitConverter.ToUInt32(bytes, 12)), dependencies.ToArray());
            }
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>The serialized files of the loaded bundles by their pseudo GUID (`bundle:&lt;file&gt;`,
    /// what references into them name): their documents, their objects once made, the script
    /// classes their MonoScripts name.</summary>
    internal static class BundleFiles
    {
        sealed class Entry
        {
            internal UnityEngine.AssetBundle Bundle;
            internal string File;
            internal List<YDocument> Documents;
            internal LoadedFile Loaded;
            internal HashSet<long> NonObjectIds;
            internal bool FullyLoaded;
            internal bool ClosureUnsupported;
        }

        static readonly Dictionary<string, Entry> s_Files = new Dictionary<string, Entry>(StringComparer.Ordinal);
        static readonly Dictionary<(string File, long Id), Type> s_Scripts = new Dictionary<(string, long), Type>();
        /// <summary>The parsed documents of bundle files, held weakly: a bundle's whole tree is
        /// needed to read its header and to build its objects, not afterwards (thousands of loaded
        /// bundles would otherwise keep their YAML alive, hundreds of MB); a collected tree is
        /// parsed again when asked for.</summary>
        static readonly Dictionary<(UnityEngine.AssetBundle, string), WeakReference<List<YDocument>>> s_Documents = new Dictionary<(UnityEngine.AssetBundle, string), WeakReference<List<YDocument>>>();

        internal static List<YDocument> Documents(UnityEngine.AssetBundle bundle, string file)
        {
            if (s_Documents.TryGetValue((bundle, file), out var weak) && weak.TryGetTarget(out var docs)) return docs;
            docs = Native.LoadDocuments($"bundle:{bundle.m_NativeId}/{file}");
            s_Documents[(bundle, file)] = new WeakReference<List<YDocument>>(docs);
            return docs;
        }

        /// <summary>Only the header documents (`AssetBundle` class 142 and `MonoScript` class 115)
        /// for bundle open; falls back to full documents when a test pre-populates
        /// <see cref="s_Documents"/> or when a host does not recognize `bundle:header:`.</summary>
        internal static List<YDocument> HeaderDocuments(UnityEngine.AssetBundle bundle, string file)
        {
            if (s_Documents.TryGetValue((bundle, file), out var weak) && weak.TryGetTarget(out var docs)) return docs;
            try
            {
                return Native.LoadDocuments($"bundle:header:{bundle.m_NativeId}/{file}");
            }
            catch (InvalidOperationException)
            {
                return Documents(bundle, file);
            }
        }

        internal static bool TryGetLoaded(string guid, long fileId, out UnityEngine.Object obj)
        {
            if (fileId != 0 && s_Files.TryGetValue(guid, out var entry) && entry.Loaded != null
                && entry.Loaded.Objects.TryGetValue(fileId, out obj))
                return true;
            obj = null;
            return false;
        }

        /// <summary>The classes the file's MonoScripts name (by assembly, namespace and class).</summary>
        internal static void RegisterScripts(string file, List<YDocument> documents, Dictionary<(string File, long Id), Type> scripts = null)
        {
            foreach (var doc in documents)
            {
                if (doc.ClassId != 115) continue;
                var body = doc.Body;
                var type = ScriptType(body);
                if (type != null) (scripts ?? s_Scripts)[("bundle:" + file, doc.FileId)] = type;
            }
        }

        internal static Type ScriptType(YNode body) => ScriptType(body.Str("m_AssemblyName"), body.Str("m_Namespace"), body.Str("m_ClassName"));

        static Type ScriptType(string assembly, string ns, string name)
        {
            var full = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) assembly = assembly.Substring(0, assembly.Length - 4);
            var found = GameDomain.Find(assembly)?.GetType(full);
            if (found != null) return found;
            found = EditorHooks.FindEngineOrEditorType(full);
            if (found != null) return found;
            if (!string.IsNullOrEmpty(assembly))
            {
                found = Type.GetType($"{full}, {assembly}", throwOnError: false);
                if (found != null) return found;
            }
            return GameDomain.FindTypeByName(full) ?? Type.GetType(full, throwOnError: false);
        }

        /// <summary>The class a MonoBehaviour's `m_Script` names in a bundle file; null when the
        /// reference is not into a bundle.</summary>
        internal static Type Script(ObjectRef script, string fileGuid, Dictionary<(string File, long Id), Type> scripts = null)
        {
            string file = script.IsLocal ? fileGuid : script.Guid;
            if (file == null || !file.StartsWith("bundle:", StringComparison.Ordinal)) return null;
            return (scripts ?? s_Scripts).TryGetValue((file, script.FileId), out var type) ? type : null;
        }

        internal static bool IsBundleScript(ObjectRef script, string fileGuid)
        {
            string file = script.IsLocal ? fileGuid : script.Guid;
            return file != null && file.StartsWith("bundle:", StringComparison.Ordinal);
        }

        /// <summary>The native id of the bundle a file (`bundle:CAB-…`) belongs to; 0 when it is not a
        /// loaded bundle's.</summary>
        internal static ulong NativeId(string guid) =>
            guid != null && s_Files.TryGetValue(guid, out var entry) ? entry.Bundle.m_NativeId : 0;

        /// <summary>A bundle file's documents given rather than read from the bundle (tests).</summary>
        internal static void KeepDocuments(UnityEngine.AssetBundle bundle, string file, List<YDocument> documents) =>
            s_Documents[(bundle, file)] = new WeakReference<List<YDocument>>(documents);

        internal static void Register(UnityEngine.AssetBundle bundle, string file, List<YDocument> headerDocs = null)
        {
            HashSet<long> nonObjectIds = null;
            if (headerDocs != null)
            {
                for (int i = 0; i < headerDocs.Count; i++)
                {
                    var doc = headerDocs[i];
                    if (doc.ClassId == 142 || doc.ClassId == 115)
                        (nonObjectIds ??= new HashSet<long>()).Add(doc.FileId);
                }
            }
            s_Files["bundle:" + file] = new Entry { Bundle = bundle, File = file, NonObjectIds = nonObjectIds };
        }

        static void MergeLoaded(Entry entry, LoadedFile built)
        {
            if (entry.Loaded == null)
            {
                entry.Loaded = built;
            }
            else
            {
                foreach (var pair in built.Objects)
                    entry.Loaded.Objects[pair.Key] = pair.Value;
                foreach (var pair in entry.Loaded.Objects)
                    built.Objects.TryAdd(pair.Key, pair.Value);
            }
            NameBuiltGraphs(entry);
        }

        /// <summary>Selectively decodes and builds the transitive local PPtr closure reachable from
        /// <paramref name="ids"/> so <see cref="UnityEngine.AssetBundle.LoadAsset"/> and external
        /// bundle references avoid decoding unrelated assets in large shared bundles. Returns false
        /// only when the host does not support <c>bundle:closure:</c> or documents are pre-populated
        /// by a unit test.</summary>
        static bool LoadClosure(Entry entry, string guid, IReadOnlyList<long> ids)
        {
            if (ids == null || ids.Count == 0 || entry.FullyLoaded) return true;
            if (entry.ClosureUnsupported) return false;
            // Pre-populated full documents (unit tests) already exist in memory.
            if (s_Documents.TryGetValue((entry.Bundle, entry.File), out var weak) && weak.TryGetTarget(out _))
                return false;
            var missing = new List<long>(ids.Count);
            for (int i = 0; i < ids.Count; i++)
            {
                long id = ids[i];
                if (id != 0
                    && (entry.Loaded == null || !entry.Loaded.Objects.ContainsKey(id))
                    && (entry.NonObjectIds == null || !entry.NonObjectIds.Contains(id)))
                    missing.Add(id);
            }
            if (missing.Count == 0) return true;
            List<YDocument> docs;
            try
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var sb = new System.Text.StringBuilder("bundle:closure:");
                sb.Append(entry.Bundle.m_NativeId.ToString(inv));
                sb.Append('/');
                sb.Append(entry.File);
                sb.Append('#');
                for (int i = 0; i < missing.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(missing[i].ToString(inv));
                }
                docs = Native.LoadDocuments(sb.ToString());
            }
            catch (InvalidOperationException)
            {
                entry.ClosureUnsupported = true;
                return false;
            }
            if (docs.Count == 0)
            {
                var nonObj = entry.NonObjectIds ??= new HashSet<long>();
                for (int i = 0; i < missing.Count; i++) nonObj.Add(missing[i]);
                return true;
            }
            if (entry.Loaded != null && entry.Loaded.Objects.Count > 0)
            {
                var filtered = new List<YDocument>(docs.Count);
                for (int i = 0; i < docs.Count; i++)
                    if (!entry.Loaded.Objects.ContainsKey(docs[i].FileId))
                        filtered.Add(docs[i]);
                docs = filtered;
            }
            if (docs.Count > 0)
            {
                // ObjectGraphBuilder attaches components and constructs Transform hierarchies before
                // MergeLoaded merges entry.Loaded.Objects into file.Objects. Require strict
                // self-containment within this closure for every GameObject's local components,
                // every Component's owner GameObject, and every Transform/RectTransform's local
                // parent and children; otherwise fall back to full-file loading.
                var presentIds = new HashSet<long>(docs.Count);
                for (int i = 0; i < docs.Count; i++) presentIds.Add(docs[i].FileId);
                for (int i = 0; i < docs.Count; i++)
                {
                    var doc = docs[i];
                    if (doc.ClassId == EngineTypes.GameObjectId)
                    {
                        foreach (var compRef in ObjectGraphBuilder.ComponentReferences(doc.Body))
                        {
                            if (!compRef.IsLocal || compRef.FileId == 0) continue;
                            if (!presentIds.Contains(compRef.FileId)) return false;
                        }
                        continue;
                    }
                    var owner = doc.Body.Ref("m_GameObject");
                    if (!owner.IsNull)
                    {
                        if (!owner.IsLocal || !presentIds.Contains(owner.FileId)) return false;
                    }
                    if (doc.ClassId == EngineTypes.TransformId || doc.ClassId == EngineTypes.RectTransformId)
                    {
                        var father = ObjectGraphBuilder.ParentOf(doc.Body);
                        if (!father.IsNull && father.IsLocal && !presentIds.Contains(father.FileId)) return false;
                        foreach (var childRef in ObjectGraphBuilder.ChildReferences(doc.Body))
                        {
                            if (!childRef.IsNull && childRef.IsLocal && !presentIds.Contains(childRef.FileId))
                                return false;
                        }
                    }
                }
                ObjectGraphBuilder.Build(docs, entry.File, guid, ObjectGraphBuilder.Kind.Bundle, null, f => MergeLoaded(entry, f));
            }
            // Remember requested IDs that do not produce UnityEngine.Object instances (such as
            // MonoScript 115, AssetBundle 142, or missing scripts) so repeated lookups do not
            // re-decode them on every invocation.
            for (int i = 0; i < missing.Count; i++)
            {
                long id = missing[i];
                if (entry.Loaded == null || !entry.Loaded.Objects.ContainsKey(id))
                    (entry.NonObjectIds ??= new HashSet<long>()).Add(id);
            }
            return true;
        }

        static void LoadFull(Entry entry, string guid)
        {
            if (entry.FullyLoaded) return;
            entry.FullyLoaded = true;
            var docs = Documents(entry.Bundle, entry.File);
            if (entry.Loaded != null && entry.Loaded.Objects.Count > 0)
            {
                var remaining = new List<YDocument>(docs.Count);
                foreach (var doc in docs)
                    if (!entry.Loaded.Objects.ContainsKey(doc.FileId))
                        remaining.Add(doc);
                docs = remaining;
            }
            if (docs.Count > 0)
            {
                // Named as soon as the file's objects exist, before any of them is read or a
                // script's callback can run an effect.
                ObjectGraphBuilder.Build(docs, entry.File, guid, ObjectGraphBuilder.Kind.Bundle, null, f => MergeLoaded(entry, f));
            }
        }

        /// <summary>Selectively decodes and builds only the requested local object IDs and their
        /// transitive local closure so <see cref="UnityEngine.AssetBundle.LoadAsset"/> avoids
        /// decoding every unrelated asset in a large bundle.</summary>
        internal static void LoadSubset(string guid, List<long> ids)
        {
            if (ids == null || ids.Count == 0 || !s_Files.TryGetValue(guid, out var entry) || entry.FullyLoaded) return;
            if (!LoadClosure(entry, guid, ids))
                LoadFull(entry, guid);
        }

        /// <summary>An object of a bundle file, loaded selectively by transitive local closure on
        /// first use (falling back to full-file decoding only for pre-populated test documents or
        /// hosts without closure support).</summary>
        internal static UnityEngine.Object Load(string guid, long fileId)
        {
            if (!s_Files.TryGetValue(guid, out var entry)) return null;
            if (entry.Loaded != null && entry.Loaded.Objects.TryGetValue(fileId, out var existing)) return existing;
            if (entry.NonObjectIds != null && entry.NonObjectIds.Contains(fileId)) return null;
            if (!entry.FullyLoaded)
            {
                if (LoadClosure(entry, guid, new[] { fileId }))
                    return entry.Loaded != null && entry.Loaded.Objects.TryGetValue(fileId, out var selective) ? selective : null;
                LoadFull(entry, guid);
            }
            return entry.Loaded != null && entry.Loaded.Objects.TryGetValue(fileId, out var obj) ? obj : null;
        }

        /// <summary>A built VisualEffectAsset of a bundle's asset file learns the path its
        /// bundle's container lists it under (the project path it was built from), which tells
        /// it the project graph whose programs it runs with.</summary>
        static void NameBuiltGraphs(Entry entry)
        {
            var bundle = entry.Bundle;
            if (bundle == null || entry.File != bundle.m_AssetFile) return;
            foreach (var (name, _, _, asset) in bundle.m_Container)
                if (entry.Loaded.Objects.TryGetValue(asset, out var obj) && obj is UnityEngine.VFX.VisualEffectAsset graph) graph.NameBuiltPath(name);
        }

        internal static void Unregister(string file, bool destroyObjects)
        {
            var guid = "bundle:" + file;
            if (!s_Files.TryGetValue(guid, out var entry)) return;
            s_Files.Remove(guid);
            s_Documents.Remove((entry.Bundle, file));
            var keys = s_Scripts.Keys.Where(k => k.File == guid).ToList();
            foreach (var k in keys) s_Scripts.Remove(k);
            if (destroyObjects && entry.Loaded != null)
                foreach (var obj in entry.Loaded.Objects.Values)
                    if (obj != null && !(obj is UnityEngine.Shader) && !(obj is UnityEngine.Component)) UnityEngine.Object.DestroyImmediate(obj, true);
        }
    }
}

namespace UnityEngine
{
    public enum AssetBundleLoadResult
    {
        Success = 0,
        Cancelled = 1,
        NotMatchingCrc = 2,
        FailedCache = 3,
        NotValidAssetBundle = 4,
        NoSerializedData = 5,
        NotCompatible = 6,
        AlreadyLoaded = 7,
        FailedRead = 8,
        FailedDecompression = 9,
        FailedWrite = 10,
        FailedDeleteRecompressionTarget = 11,
        RecompressionTargetIsLoaded = 12,
        RecompressionTargetExistsButNotArchive = 13,
    }

    /// <summary>How a bundle is compressed (the recompression API's argument).</summary>
    [global::System.Serializable] public partial struct BuildCompression
    {
        CompressionType m_Compression;
        CompressionLevel m_Level;
        uint m_BlockSize;

        BuildCompression(CompressionType compression, CompressionLevel level, uint blockSize)
        {
            m_Compression = compression;
            m_Level = level;
            m_BlockSize = blockSize;
        }

        public static readonly BuildCompression Uncompressed = new BuildCompression(CompressionType.None, CompressionLevel.Maximum, 128 * 1024);
        public static readonly BuildCompression LZ4 = new BuildCompression(CompressionType.Lz4HC, CompressionLevel.Maximum, 128 * 1024);
        public static readonly BuildCompression LZMA = new BuildCompression(CompressionType.Lzma, CompressionLevel.Maximum, 128 * 1024);
        public static readonly BuildCompression UncompressedRuntime = Uncompressed;
        public static readonly BuildCompression LZ4Runtime = new BuildCompression(CompressionType.Lz4, CompressionLevel.Maximum, 128 * 1024);

        public CompressionType compression { get => m_Compression; private set => m_Compression = value; }
        public CompressionLevel level { get => m_Level; private set => m_Level = value; }
        public uint blockSize { get => m_BlockSize; private set => m_BlockSize = value; }
    }
}

namespace UnityEngine
{
    public enum CompressionType
    {
        None = 0,
        Lzma = 1,
        Lz4 = 2,
        Lz4HC = 3,
    }

    public enum CompressionLevel
    {
        None = 0,
        Fastest = 1,
        Fast = 2,
        Normal = 3,
        High = 4,
        Maximum = 5,
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;

    internal sealed class AssetBundleCreateRequestState : AsyncOperationState
    {
        internal AssetBundle AssetBundle;
    }

    internal sealed class AssetBundleRequestState : AsyncOperationState
    {
        internal Object Asset;
        internal Object[] AllAssets = Array.Empty<Object>();
    }

    internal sealed class AssetBundleRecompressState : AsyncOperationState
    {
        internal string InputPath;
        internal string OutputPath;
        internal AssetBundleLoadResult Result;
    }
}

