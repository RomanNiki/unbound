using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>The `crc` of AssetBundle.LoadFromFile / LoadFromMemory / LoadFromStream and their
    /// async wrappers, at the managed seam: what each sends to `bundle-open`, and what a native
    /// refusal (the archive check of a nonzero CRC, see the assets crate) gives back. The native side
    /// is a stand-in that accepts 0 or <see cref="Good"/> and refuses any other CRC without
    /// registering anything. Pending async operations are global, hence the frame collection.</summary>
    [Collection("Frames")]
    public unsafe class AssetBundleCrcTests : IDisposable
    {
        const uint Good = 3156288925;
        const uint Bad = Good ^ 1;
        static readonly FieldInfo Api = typeof(Native).GetField("s_Api", BindingFlags.Static | BindingFlags.NonPublic);
        static readonly FieldInfo Ready = typeof(Native).GetField("s_Ready", BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo RunPending = typeof(AsyncOperations).GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic);
        static readonly List<string> s_Opens = new List<string>();
        static readonly List<ulong> s_Closes = new List<ulong>();
        static ulong s_NextId;
        static bool s_FailRead;
        static string[] s_OpenFiles;
        static Func<string, byte[]> s_LoadDocuments;
        readonly object previousApi, previousReady;
        readonly string file, offsetFile;
        readonly byte[] bytes = { 0x55, 0x6e, 0x69, 0x74, 0x79, 0x46, 0x53, 0x00, 1, 2, 3 };
        readonly List<string> errors = new List<string>();

        public AssetBundleCrcTests()
        {
            previousApi = Api.GetValue(null);
            previousReady = Ready.GetValue(null);
            try
            {
                var api = new NativeApi { Version = NativeApi.CurrentVersion, Call = &Call, LoadDocuments = &LoadDocuments, FreeBuffer = &Free };
                Native.Initialize(&api);
                s_Opens.Clear();
                s_Closes.Clear();
                s_NextId = 9000;
                s_FailRead = false;
                s_OpenFiles = null;
                s_LoadDocuments = null;
                file = Path.Combine(Path.GetTempPath(), $"unbound-crc-{Guid.NewGuid():N}.bundle");
                File.WriteAllBytes(file, bytes);
                // The same archive three bytes into a file, for the offset routes (its header is read there).
                offsetFile = file + ".offset";
                File.WriteAllBytes(offsetFile, new byte[] { 7, 7, 7 }.Concat(bytes).ToArray());
                Application.logMessageReceivedThreaded += Capture;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Application.logMessageReceivedThreaded -= Capture;
            foreach (var bundle in AssetBundle.GetAllLoadedAssetBundles_Native())
                if (bundle.m_NativeId >= 9000) bundle.Unload(false);
            s_FailRead = false;
            s_OpenFiles = null;
            s_LoadDocuments = null;
            Ready.SetValue(null, previousReady);
            Api.SetValue(null, previousApi);
            if (file != null && File.Exists(file)) File.Delete(file);
            if (offsetFile != null && File.Exists(offsetFile)) File.Delete(offsetFile);
        }

        void Capture(string message, string stack, LogType type)
        {
            if (type == LogType.Error) errors.Add(message);
        }

        [UnmanagedCallersOnly]
        static int Call(byte* method, int methodLength, byte* request, int requestLength, NativeBuffer* response)
        {
            int status = 0;
            string result = "{}";
            string operation = Encoding.UTF8.GetString(method, methodLength);
            string text = Encoding.UTF8.GetString(request, requestLength);
            if (operation == "bundle-open")
            {
                s_Opens.Add(text);
                using var json = JsonDocument.Parse(text);
                uint crc = json.RootElement.TryGetProperty("crc", out var c) ? c.GetUInt32() : 0;
                if (crc != 0 && crc != Good)
                {
                    status = 1;
                    result = $"CRC mismatch: the AssetBundle's uncompressed content has CRC {Good}, not the expected {crc}";
                }
                else if (s_OpenFiles != null)
                    result = JsonSerializer.Serialize(new { id = ++s_NextId, files = s_OpenFiles.Select(p => new { path = p, serialized = true }).ToArray(), unityVersion = "6000.0.71f1" });
                else if (s_FailRead)
                    result = JsonSerializer.Serialize(new { id = ++s_NextId, files = new[] { new { path = "CAB-bad", serialized = true } }, unityVersion = "6000.0.71f1" });
                else result = JsonSerializer.Serialize(new { id = ++s_NextId, files = Array.Empty<object>(), unityVersion = "6000.0.71f1" });
            }
            else if (operation == "bundle-close")
            {
                using var json = JsonDocument.Parse(text);
                s_Closes.Add(json.RootElement.GetProperty("id").GetUInt64());
            }
            var bytes = Encoding.UTF8.GetBytes(result);
            response->Data = (byte*)NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));
            response->Length = bytes.Length;
            bytes.CopyTo(new Span<byte>(response->Data, bytes.Length));
            return status;
        }

        [UnmanagedCallersOnly]
        static int LoadDocuments(byte* path, int pathLength, NativeBuffer* response)
        {
            if (s_LoadDocuments != null)
            {
                string key = Encoding.UTF8.GetString(path, pathLength);
                var data = s_LoadDocuments(key);
                if (data != null)
                {
                    response->Data = (byte*)NativeMemory.Alloc((nuint)Math.Max(data.Length, 1));
                    response->Length = data.Length;
                    data.CopyTo(new Span<byte>(response->Data, data.Length));
                    return 0;
                }
            }
            var err = Encoding.UTF8.GetBytes("corrupt serialized file");
            response->Data = (byte*)NativeMemory.Alloc((nuint)err.Length);
            response->Length = err.Length;
            err.CopyTo(new Span<byte>(response->Data, err.Length));
            return 1;
        }

        [UnmanagedCallersOnly]
        static void Free(NativeBuffer buffer) => NativeMemory.Free(buffer.Data);

        static JsonElement LastOpen()
        {
            Assert.NotEmpty(s_Opens);
            return JsonDocument.Parse(s_Opens[^1]).RootElement.Clone();
        }

        void AssertMemoryRequest(uint crc)
        {
            var request = LastOpen();
            Assert.Equal(Convert.ToBase64String(bytes), request.GetProperty("data").GetString());
            Assert.Equal(crc, request.GetProperty("crc").GetUInt32());
            Assert.False(request.TryGetProperty("path", out _));
        }

        static void Unload(AssetBundle bundle)
        {
            Assert.NotNull(bundle);
            bundle.Unload(false);
        }

        [Fact]
        public void EveryRouteSendsItsCrc()
        {
            Unload(AssetBundle.LoadFromFile(file));
            var request = LastOpen();
            Assert.Equal(Path.GetFullPath(file), request.GetProperty("path").GetString());
            Assert.Equal(0UL, request.GetProperty("offset").GetUInt64());
            Assert.True(request.TryGetProperty("crc", out var sentCrc), "bundle-open must include its CRC");
            Assert.Equal(0U, sentCrc.GetUInt32());

            Unload(AssetBundle.LoadFromFile(offsetFile, Good, 3));
            request = LastOpen();
            Assert.Equal(3UL, request.GetProperty("offset").GetUInt64());
            Assert.Equal(Good, request.GetProperty("crc").GetUInt32());
            Assert.False(request.TryGetProperty("data", out _));

            Unload(AssetBundle.LoadFromMemory(bytes));
            AssertMemoryRequest(0);
            Unload(AssetBundle.LoadFromMemory(bytes, Good));
            AssertMemoryRequest(Good);
            // A stream's bytes go as memory, with its CRC.
            Unload(AssetBundle.LoadFromStream(new MemoryStream(bytes), Good));
            AssertMemoryRequest(Good);
            Unload(AssetBundle.LoadFromStream(new MemoryStream(bytes), Good, 4096));
            AssertMemoryRequest(Good);
            Assert.Empty(errors);
        }

        [Fact]
        public void AMismatchIsReportedAndLoadsNothing()
        {
            var loaded = AssetBundle.GetAllLoadedAssetBundles_Native().Length;
            Assert.Null(AssetBundle.LoadFromFile(file, Bad));
            Assert.Null(AssetBundle.LoadFromFile(offsetFile, Bad, 3));
            Assert.Null(AssetBundle.LoadFromMemory(bytes, Bad));
            Assert.Null(AssetBundle.LoadFromStream(new MemoryStream(bytes), Bad));
            Assert.Null(AssetBundle.LoadFromStream(new MemoryStream(bytes), Bad, 4096));
            Assert.Equal(5, s_Opens.Count);
            Assert.Equal(5, errors.Count);
            Assert.All(errors, e => Assert.Contains("CRC mismatch", e));
            Assert.Contains(errors, e => e.Contains(file));
            Assert.Contains(errors, e => e.Contains("'Memory'"));
            Assert.Contains(errors, e => e.Contains("'IO.Stream'"));
            // Nothing was registered on either side: no bundle to close, none loaded.
            Assert.Empty(s_Closes);
            Assert.Equal(loaded, AssetBundle.GetAllLoadedAssetBundles_Native().Length);
        }

        [Fact]
        public void AsyncWrappersCompleteWithNullOnTheNextFrame()
        {
            var requests = new[]
            {
                AssetBundle.LoadFromFileAsync(file, Bad),
                AssetBundle.LoadFromFileAsync(offsetFile, Bad, 3),
                AssetBundle.LoadFromMemoryAsync(bytes, Bad),
                AssetBundle.LoadFromStreamAsync(new MemoryStream(bytes), Bad),
                AssetBundle.LoadFromStreamAsync(new MemoryStream(bytes), Bad, 4096),
            };
            var good = AssetBundle.LoadFromMemoryAsync(bytes, Good);
            int completed = 0;
            foreach (var request in requests)
            {
                Assert.False(request.isDone);
                Assert.Equal(0.9f, request.progress);
                Assert.Null(request.assetBundle);
                request.completed += _ => completed++;
            }
            Assert.False(good.isDone);
            Assert.Equal(5, errors.Count);
            RunPending.Invoke(null, null);
            Assert.Equal(5, completed);
            foreach (var request in requests)
            {
                Assert.True(request.isDone);
                Assert.Null(request.assetBundle);
            }
            Assert.True(good.isDone);
            Unload(good.assetBundle);
            Assert.Equal(5, errors.Count);
        }

        [Fact]
        public void LoadedBundleIdentityFollowsReleaseGatingAndCleansUpOnReadFailure()
        {
            // Verify default(AssetIdScope) does not clobber an active AsAssets() scope on unmeasured releases.
            using (ObjectRegistry.AsAssets())
            {
                var bundle = AssetBundle.LoadFromMemory(bytes);
                Assert.NotNull(bundle);
                try
                {
                    if (Compat.SceneFileInstanceIdsMeasured)
                    {
                        Assert.True(bundle.GetInstanceID() > 0);
                        Assert.True(bundle.IsPersistentAsset);
                    }
                    else
                    {
                        Assert.False(bundle.IsPersistentAsset);
                    }
                    // Outer AsAssets() scope must remain intact after FromOpened returns.
                    var after = new Texture2D(1, 1);
                    try { Assert.True(after.GetInstanceID() > 0); }
                    finally { Object.DestroyImmediate(after); }
                }
                finally
                {
                    bundle.Unload(false);
                }
            }

            // Outside AsAssets(), sign follows Compat.SceneFileInstanceIdsMeasured directly.
            var standalone = AssetBundle.LoadFromMemory(bytes);
            Assert.NotNull(standalone);
            try
            {
                Assert.Equal(Compat.SceneFileInstanceIdsMeasured ? 1 : -1, Math.Sign(standalone.GetInstanceID()));
                Assert.Equal(Compat.SceneFileInstanceIdsMeasured, standalone.IsPersistentAsset);
            }
            finally
            {
                standalone.Unload(false);
            }

            // Failed ReadContents unregisters and marks the created AssetBundle destroyed without leaking.
            int beforeCount = ObjectRegistry.All(typeof(AssetBundle)).Count;
            s_FailRead = true;
            try
            {
                Assert.Null(AssetBundle.LoadFromMemory(bytes));
                Assert.Single(s_Closes, id => id >= 9000 && id == s_NextId);
                Assert.Equal(beforeCount, ObjectRegistry.All(typeof(AssetBundle)).Count);
                Assert.Contains(errors, e => e.Contains("Failed to read the AssetBundle"));
            }
            finally
            {
                s_FailRead = false;
            }
        }

        static byte[] EncodeUyb1(params (int ClassId, long FileId, string TypeName, YNode Body)[] docs)
        {
            static void WriteU32(MemoryStream ms, uint v)
            {
                Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI32(MemoryStream ms, int v)
            {
                Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI64(MemoryStream ms, long v)
            {
                Span<byte> b = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteStr(MemoryStream ms, string s)
            {
                var utf8 = Encoding.UTF8.GetBytes(s ?? "");
                WriteU32(ms, (uint)utf8.Length);
                ms.Write(utf8);
            }
            static void WriteNode(MemoryStream ms, YNode n)
            {
                if (n == null || n.Kind == YKind.Null) { ms.WriteByte(0); return; }
                if (n.Kind == YKind.Scalar) { ms.WriteByte(1); WriteStr(ms, n.Scalar); return; }
                if (n.Kind == YKind.Seq)
                {
                    ms.WriteByte(2);
                    WriteU32(ms, (uint)n.Items.Length);
                    foreach (var item in n.Items) WriteNode(ms, item);
                    return;
                }
                ms.WriteByte(3);
                WriteU32(ms, (uint)n.Keys.Length);
                for (int i = 0; i < n.Keys.Length; i++) { WriteStr(ms, n.Keys[i]); WriteNode(ms, n.Values[i]); }
            }
            using var ms = new MemoryStream();
            ms.Write("UYB1"u8);
            WriteU32(ms, (uint)docs.Length);
            foreach (var (classId, fileId, typeName, body) in docs)
            {
                WriteI32(ms, classId);
                WriteI64(ms, fileId);
                ms.WriteByte(0);
                WriteStr(ms, typeName);
                WriteNode(ms, body);
            }
            return ms.ToArray();
        }

        [Fact]
        public void SelectiveLoadAssetUsesIdsKeyPreservesIdentityAndFallsBackForIncompleteGameObjects()
        {
            var headerDoc = (142, 1L, "AssetBundle", TestYaml.DocumentBody(@"AssetBundle:
  m_Name: selective
  m_PreloadTable:
  - {fileID: 100}
  - {fileID: 115}
  - {fileID: 999, guid: deadbeefdeadbeefdeadbeefdeadbeef, type: 3}
  - {fileID: 200}
  - {fileID: 300}
  - {fileID: 400}
  - {fileID: 401}
  - {fileID: 501}
  m_Container:
  - first: assets/alpha.txt
    second:
      preloadIndex: 0
      preloadSize: 3
      asset: {fileID: 100}
  - first: assets/beta.txt
    second:
      preloadIndex: 3
      preloadSize: 1
      asset: {fileID: 200}
  - first: assets/bare.prefab
    second:
      preloadIndex: 4
      preloadSize: 1
      asset: {fileID: 300}
  - first: assets/split.prefab
    second:
      preloadIndex: 5
      preloadSize: 2
      asset: {fileID: 400}
  - first: assets/orphan.prefab
    second:
      preloadIndex: 7
      preloadSize: 1
      asset: {fileID: 501}
"));
            var scriptDoc = (115, 115L, "MonoScript", TestYaml.DocumentBody("MonoScript:\n  m_Name: FakeScript\n  m_ClassName: MissingType\n  m_Namespace: ''\n  m_AssemblyName: ''\n"));
            var alphaDoc = (49, 100L, "TextAsset", TestYaml.DocumentBody("TextAsset:\n  m_Name: alpha\n  m_Script: hello-alpha\n"));
            var betaDoc = (49, 200L, "TextAsset", TestYaml.DocumentBody("TextAsset:\n  m_Name: beta\n  m_Script: hello-beta\n"));
            var bareGoDoc = (1, 300L, "GameObject", TestYaml.DocumentBody("GameObject:\n  m_Name: bare\n  m_Component:\n  - component: {fileID: 301}\n"));
            var bareTrDoc = (4, 301L, "Transform", TestYaml.DocumentBody("Transform:\n  m_GameObject: {fileID: 300}\n"));
            // Split parent/child hierarchy: 400/401 lists child Transform 403, which is omitted from subset [400, 401].
            var parentGoDoc = (1, 400L, "GameObject", TestYaml.DocumentBody("GameObject:\n  m_Name: parent\n  m_Component:\n  - component: {fileID: 401}\n"));
            var parentTrDoc = (4, 401L, "Transform", TestYaml.DocumentBody("Transform:\n  m_GameObject: {fileID: 400}\n  m_Children:\n  - {fileID: 403}\n"));
            var childGoDoc = (1, 402L, "GameObject", TestYaml.DocumentBody("GameObject:\n  m_Name: child\n  m_Component:\n  - component: {fileID: 403}\n"));
            var childTrDoc = (4, 403L, "Transform", TestYaml.DocumentBody("Transform:\n  m_GameObject: {fileID: 402}\n  m_Father: {fileID: 401}\n"));
            // Orphaned component: Transform 501 whose owner GameObject 500 is omitted from subset [501].
            var orphanGoDoc = (1, 500L, "GameObject", TestYaml.DocumentBody("GameObject:\n  m_Name: owner\n  m_Component:\n  - component: {fileID: 501}\n"));
            var orphanTrDoc = (4, 501L, "Transform", TestYaml.DocumentBody("Transform:\n  m_GameObject: {fileID: 500}\n"));
            var allDocs = new[] { headerDoc, scriptDoc, alphaDoc, betaDoc, bareGoDoc, bareTrDoc, parentGoDoc, parentTrDoc, childGoDoc, childTrDoc, orphanGoDoc, orphanTrDoc };

            var requestedKeys = new List<string>();
            s_OpenFiles = new[] { "CAB-selective" };
            s_LoadDocuments = key =>
            {
                requestedKeys.Add(key);
                if (key.StartsWith("bundle:header:", StringComparison.Ordinal))
                    return EncodeUyb1(headerDoc, scriptDoc);
                if (key.StartsWith("bundle:closure:", StringComparison.Ordinal) || key.StartsWith("bundle:ids:", StringComparison.Ordinal))
                {
                    int hash = key.LastIndexOf('#');
                    var spec = key.Substring(hash + 1);
                    int bar = spec.IndexOf('|');
                    var seedsPart = bar >= 0 ? spec.Substring(0, bar) : spec;
                    var skipPart = bar >= 0 ? spec.Substring(bar + 1) : "";
                    var wanted = new HashSet<long>(seedsPart.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse));
                    var skipped = new HashSet<long>(skipPart.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse));
                    return EncodeUyb1(allDocs.Where(d => wanted.Contains(d.Item2) && !skipped.Contains(d.Item2)).ToArray());
                }
                return EncodeUyb1(allDocs);
            };

            var bundle = AssetBundle.LoadFromMemory(bytes);
            Assert.NotNull(bundle);
            try
            {
                // Opening only requests header documents, never the full archive.
                Assert.Single(requestedKeys);
                Assert.StartsWith("bundle:header:", requestedKeys[0]);

                // Loading alpha selectively requests only id 100 (MonoScript 115 from header and
                // external preload 999 are both skipped).
                var alpha = bundle.LoadAsset<TextAsset>("assets/alpha.txt");
                Assert.NotNull(alpha);
                Assert.Equal("hello-alpha", alpha.text);
                Assert.Equal(2, requestedKeys.Count);
                Assert.EndsWith("#100", requestedKeys[1]);

                // Re-loading alpha (and requesting a non-matching type whose sub-asset loop skips
                // external preload 999 and MonoScript 115) triggers zero additional native calls.
                Assert.Same(alpha, bundle.LoadAsset<TextAsset>("assets/alpha.txt"));
                Assert.Null(bundle.LoadAsset<Sprite>("assets/alpha.txt"));
                Assert.Equal(2, requestedKeys.Count);

                // Loading split.prefab (missing child Transform 403 in subset [400, 401]) must bail
                // out of subset build and fall back to full load so the parent/child hierarchy stays intact.
                var parent = bundle.LoadAsset<GameObject>("assets/split.prefab");
                Assert.NotNull(parent);
                Assert.Equal(1, parent.transform.childCount);
                Assert.Equal("child", parent.transform.GetChild(0).name);
                Assert.Same(parent.transform, parent.transform.GetChild(0).parent);
                Assert.Contains(requestedKeys, k => k.StartsWith($"bundle:{bundle.m_NativeId}/CAB-selective", StringComparison.Ordinal));
                Assert.Same(alpha, bundle.LoadAsset<TextAsset>("assets/alpha.txt"));

                // Bare prefab and orphan transform also resolved cleanly via the intact full load.
                var bare = bundle.LoadAsset<GameObject>("assets/bare.prefab");
                Assert.NotNull(bare);
                Assert.NotNull(bare.transform);
                var orphanTr = bundle.LoadAsset<Transform>("assets/orphan.prefab");
                Assert.NotNull(orphanTr);
                Assert.Equal("owner", orphanTr.gameObject.name);

                // LoadAllAssets returns the exact same alpha instance and beta without re-loading.
                var all = bundle.LoadAllAssets();
                Assert.Contains(all, o => ReferenceEquals(o, alpha));
                Assert.Contains(all, o => o is TextAsset t && t.text == "hello-beta");
            }
            finally
            {
                bundle.Unload(true);
            }

            // Dedicated control on a fresh bundle: an orphaned component subset (Transform 501 without
            // owner GameObject 500) bails out of LoadSubset and falls back to full load cleanly.
            requestedKeys.Clear();
            var bundle2 = AssetBundle.LoadFromMemory(bytes);
            Assert.NotNull(bundle2);
            try
            {
                var orphanTr = bundle2.LoadAsset<Transform>("assets/orphan.prefab");
                Assert.NotNull(orphanTr);
                Assert.Equal("owner", orphanTr.gameObject.name);
                Assert.Same(orphanTr, orphanTr.gameObject.transform);
                Assert.Contains(requestedKeys, k => k.StartsWith($"bundle:{bundle2.m_NativeId}/CAB-selective", StringComparison.Ordinal));
            }
            finally
            {
                bundle2.Unload(true);
            }
        }
    }
}
