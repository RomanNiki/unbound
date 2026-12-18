using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Unbound.Runtime;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class AndroidRuntimeParityTests
    {
        static YNode Scalar(string value) => new YNode { Kind = YKind.Scalar, Scalar = value };

        static YNode Seq(params YNode[] items) => new YNode { Kind = YKind.Seq, Items = items };

        static YNode Map(params (string Key, YNode Value)[] entries)
        {
            var keys = new string[entries.Length];
            var vals = new YNode[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                keys[i] = entries[i].Key;
                vals[i] = entries[i].Value;
            }
            return new YNode { Kind = YKind.Map, Keys = keys, Values = vals };
        }

        static YNode Ref(long fileId) => Map(("fileID", Scalar(fileId.ToString())));

        [Fact]
        public void PrefabAsset_RootComponentResolvesWhenChildAppearsBeforeRootInYaml()
        {
            // Reproduces a prefab where a child GameObject document appears before the root
            // GameObject (m_Father: 0) that owns the requested Component.
            var childGo = new YDocument
            {
                ClassId = 1,
                FileId = 100,
                TypeName = "GameObject",
                Body = Map(
                    ("m_Name", Scalar("ChildButton")),
                    ("m_Component", Seq(Map(("component", Ref(200))))),
                    ("m_IsActive", Scalar("1"))),
            };
            var childTr = new YDocument
            {
                ClassId = 4,
                FileId = 200,
                TypeName = "Transform",
                Body = Map(
                    ("m_GameObject", Ref(100)),
                    ("m_Father", Ref(400)),
                    ("m_Children", Seq())),
            };
            var rootGo = new YDocument
            {
                ClassId = 1,
                FileId = 300,
                TypeName = "GameObject",
                Body = Map(
                    ("m_Name", Scalar("RootView")),
                    ("m_Component", Seq(Map(("component", Ref(400))), Map(("component", Ref(500))))),
                    ("m_IsActive", Scalar("1"))),
            };
            var rootTr = new YDocument
            {
                ClassId = 4,
                FileId = 400,
                TypeName = "Transform",
                Body = Map(
                    ("m_GameObject", Ref(300)),
                    ("m_Father", Ref(0)),
                    ("m_Children", Seq(Ref(200)))),
            };
            var rootCanvas = new YDocument
            {
                ClassId = 223,
                FileId = 500,
                TypeName = "Canvas",
                Body = Map(
                    ("m_GameObject", Ref(300)),
                    ("m_Enabled", Scalar("1"))),
            };

            var file = ObjectGraphBuilder.Build(
                new List<YDocument> { childGo, childTr, rootGo, rootTr, rootCanvas },
                "Assets/Resources/SampleView.prefab",
                "0123456789abcdef0123456789abcdef",
                ObjectGraphBuilder.Kind.PrefabAsset,
                null);

            var mainGo = Assert.IsType<GameObject>(file.MainObject);
            Assert.Equal("RootView", mainGo.name);
            Assert.NotNull(mainGo.GetComponent<Canvas>());
        }

        [Fact]
        public void AndroidTouches_PopulateInputTouchesAndTouchSupported()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            try
            {
                ProjectInfo.IsAndroidPlayer = true;
                Assert.True(Input.touchSupported);

                var inputTouches = new[]
                {
                    new Touch
                    {
                        fingerId = 3,
                        position = new Vector2(420f, 310f),
                        rawPosition = new Vector2(400f, 300f),
                        deltaPosition = new Vector2(20f, 10f),
                        phase = TouchPhase.Moved,
                        tapCount = 1,
                        type = TouchType.Direct,
                    },
                };
                Input.SetAndroidTouches(inputTouches);
                unsafe
                {
                    var keys = stackalloc byte[64];
                    var frame = new FrameInput
                    {
                        RealDeltaTime = 1.0 / 60.0,
                        ScreenWidth = 1920,
                        ScreenHeight = 1080,
                        MouseX = 420f,
                        MouseY = 770f,
                        MouseButtons = 1,
                        PointerKnown = 1,
                        Focused = 1,
                        Keys = keys,
                    };
                    Input.BeginFrame(&frame);
                }

                Assert.Equal(1, Input.touchCount);
                var t = Input.GetTouch(0);
                Assert.Equal(3, t.fingerId);
                Assert.Equal(TouchPhase.Moved, t.phase);
                Assert.Equal(420f, t.position.x);
                Assert.Equal(310f, t.position.y);
                Assert.True(Input.GetMouseButton(0));
            }
            finally
            {
                Input.SetAndroidTouches(ReadOnlySpan<Touch>.Empty);
                unsafe
                {
                    var empty = new FrameInput();
                    Input.BeginFrame(&empty);
                }
                ProjectInfo.IsAndroidPlayer = prevAndroid;
            }
        }

        [Fact]
        public void AndroidGpuIdentity_OverridesSystemInfoGraphicsStrings()
        {
            var prev = typeof(MachineIdentity).GetField("s_AndroidGpu",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)?.GetValue(null);
            try
            {
                MachineIdentity.SetAndroidGpu("Adreno (TM) 740", "Qualcomm", "OpenGL ES 3.2", 0x5143, 0x0740);
                var gpu = MachineIdentity.Graphics;
                Assert.NotNull(gpu);
                Assert.Equal("Adreno (TM) 740", gpu.Name);
                Assert.Equal("Qualcomm", gpu.Vendor);
                Assert.Equal("OpenGL ES 3.2", gpu.Version);
                Assert.Equal(0x5143, gpu.VendorId);
                Assert.Equal(0x0740, gpu.DeviceId);
            }
            finally
            {
                typeof(MachineIdentity).GetField("s_AndroidGpu",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)?.SetValue(null, prev);
            }
        }

        [Fact]
        public void AndroidOs_OverridesSystemInfoOperatingSystemAndDeviceType()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            var osField = typeof(MachineIdentity).GetField("s_AndroidOperatingSystem",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var modelField = typeof(MachineIdentity).GetField("s_AndroidDeviceModel",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var prevOs = osField?.GetValue(null);
            var prevModel = modelField?.GetValue(null);
            try
            {
                ProjectInfo.IsAndroidPlayer = true;
                MachineIdentity.SetAndroidOs("Android OS 14 / API-34 (TEST/123)", "Generic Phone");
                Assert.Equal("Android OS 14 / API-34 (TEST/123)", SystemInfo.operatingSystem);
                Assert.Equal("Generic Phone", SystemInfo.deviceModel);
                Assert.Equal(DeviceType.Handheld, SystemInfo.deviceType);
            }
            finally
            {
                osField?.SetValue(null, prevOs);
                modelField?.SetValue(null, prevModel);
                ProjectInfo.IsAndroidPlayer = prevAndroid;
            }
        }

        [Fact]
        public void ExternalTexture_ReplaceImageClearsExternalFlagForCpuUpload()
        {
            var tex = Texture2D.CreateExternalTexture(4, 4, TextureFormat.RGBA32, false, false, new IntPtr(0x1234));
            Assert.True(tex.IsExternalTexture);
            Assert.True(tex.ReplaceImage(2, 2, TextureFormat.RGBA32, false));
            Assert.False(tex.IsExternalTexture);
            tex.SetPixels32(new[] { new Color32(255, 0, 0, 255), new Color32(0, 255, 0, 255), new Color32(0, 0, 255, 255), new Color32(255, 255, 255, 255) });
            tex.Apply(false, false);
            Assert.Equal(2, tex.width);
            Assert.Equal(2, tex.height);
        }

        [Fact]
        public void UnityWebRequest_MainThreadIsDonePollCompletesLocalFile()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"unbound_uwr_{Guid.NewGuid():N}.txt");
            File.WriteAllText(tempFile, "hello-android");
            try
            {
                using var req = UnityEngine.Networking.UnityWebRequest.Get(tempFile);
                req.SendWebRequest();
                int guard = 0;
                while (!req.isDone && guard++ < 200)
                    System.Threading.Thread.Sleep(5);
                Assert.True(req.isDone);
                Assert.Equal(UnityEngine.Networking.UnityWebRequest.Result.Success, req.result);
                Assert.Equal("hello-android", req.downloadHandler.text);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [Fact]
        public unsafe void AndroidPlayerShims_RedirectGenericDelegateAndKeepNativeCommandLine()
        {
            const string source = @"
using System;
using System.Runtime.InteropServices;
public static class AndroidShimProbe
{
    public static string Seen = """";
    static void Record(string a, int b, string c) => Seen = a + ""$"" + b + ""$"" + c;
    public static IntPtr MakeCallback() => Marshal.GetFunctionPointerForDelegate(new Action<string, int, string>(Record));
    public static string[] Args() => Environment.GetCommandLineArgs();
}";
            var image = WideFloatsTests.Emit(WideFloatsTests.Compilation(source, Microsoft.CodeAnalysis.OptimizationLevel.Release, "AndroidShimProbe")).Image;
            var rewritten = Unbound.Host.FrameworkShims.RedirectForPlayer(Unbound.Host.NativeCallbacks.KeepAlive(image));
            var asm = new System.Runtime.Loader.AssemblyLoadContext("android-shim-" + Guid.NewGuid())
                .LoadFromStream(new MemoryStream(rewritten));
            var probe = asm.GetType("AndroidShimProbe")!;

            IntPtr fn = (IntPtr)probe.GetMethod("MakeCallback")!.Invoke(null, null)!;
            Assert.NotEqual(IntPtr.Zero, fn);
            var cb = (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)fn;
            IntPtr p1 = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8("Ad");
            IntPtr p2 = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8("ok");
            try
            {
                cb(p1, 42, p2);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p1);
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p2);
            }
            Assert.Equal("Ad$42$ok", (string)probe.GetField("Seen")!.GetValue(null)!);

            // EditorProcess.GetCommandLineArgs must NOT be substituted in standalone Android player builds.
            var args = (string[])probe.GetMethod("Args")!.Invoke(null, null)!;
            Assert.Equal(Environment.GetCommandLineArgs(), args);
        }

        [Fact]
        public void AndroidPlayerShims_DeterministicMonoStringHashMatchesAddressablesCatalogMagic()
        {
            const string source = @"
public class CustomHashObj
{
    public override int GetHashCode() => 777;
    public int BaseHash() => base.GetHashCode();
}
public static class HashShimProbe
{
    public static int CatalogMagic() => ""ContentCatalogData"".GetHashCode();
    public static int BoxedString(object o) => o.GetHashCode();
    public static int GenericHash<T>(T value) => value.GetHashCode();
    public static int CustomObj() => new CustomHashObj().GetHashCode();
    public static int BaseObj() => new CustomHashObj().BaseHash();
}";
            var image = WideFloatsTests.Emit(WideFloatsTests.Compilation(source, Microsoft.CodeAnalysis.OptimizationLevel.Release, "HashShimProbe")).Image;
            var rewritten = Unbound.Host.FrameworkShims.RedirectForPlayer(Unbound.Host.NativeCallbacks.KeepAlive(image));
            var asm = new System.Runtime.Loader.AssemblyLoadContext("hash-shim-" + Guid.NewGuid())
                .LoadFromStream(new MemoryStream(rewritten));
            var probe = asm.GetType("HashShimProbe")!;

            Assert.Equal(0x0de38942, (int)probe.GetMethod("CatalogMagic")!.Invoke(null, null)!);
            Assert.Equal(0x0de38942, (int)probe.GetMethod("BoxedString")!.Invoke(null, new object[] { "ContentCatalogData" })!);
            Assert.Equal(0x0de38942, (int)probe.GetMethod("GenericHash")!.MakeGenericMethod(typeof(string)).Invoke(null, new object[] { "ContentCatalogData" })!);
            Assert.Equal(42.GetHashCode(), (int)probe.GetMethod("GenericHash")!.MakeGenericMethod(typeof(int)).Invoke(null, new object[] { 42 })!);
            Assert.Equal(777, (int)probe.GetMethod("CustomObj")!.Invoke(null, null)!);
            Assert.NotEqual(777, (int)probe.GetMethod("BaseObj")!.Invoke(null, null)!);
        }

        [Fact]
        public void AssetBundleRequests_ReadingAssetOrAssetBundleCompletesSynchronously()
        {
            var marker = ScriptableObject.CreateInstance<PreloadedSingletonFixture>();
            try
            {
                var req = AsyncOperation.BindState(new AssetBundleRequest(),
                    new AssetBundleRequestState { Asset = marker, AllAssets = new UnityEngine.Object[] { marker } });
                AsyncOperations.CompleteNextFrame(req);
                int completedCount = 0;
                req.completed += _ => completedCount++;

                Assert.False(req.isDone);
                Assert.Same(marker, req.asset);
                Assert.True(req.isDone);
                Assert.Equal(1, completedCount);
                // Subsequent reads and Complete() calls must remain idempotent.
                Assert.Single(req.allAssets);
                req.Complete();
                Assert.Equal(1, completedCount);

                var createReq = AsyncOperation.BindState(new AssetBundleCreateRequest(),
                    new AssetBundleCreateRequestState { AssetBundle = null },
                    completionProgress: 0f);
                AsyncOperations.CompleteNextFrame(createReq);
                int createCompleted = 0;
                createReq.completed += _ => createCompleted++;

                Assert.False(createReq.isDone);
                Assert.Null(createReq.assetBundle);
                Assert.True(createReq.isDone);
                Assert.Equal(1, createCompleted);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(marker);
            }
        }

        [Fact]
        public void PrepareStartupScene_PreservesPackedBuildScenesOnAndroidPlayer()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevPlaying = EditorSession.IsPlaying;
            var prevScenes = new List<(string Path, string Guid)>(ProjectInfo.BuildScenes);
            try
            {
                ProjectInfo.IsAndroidPlayer = true;
                EditorSession.IsPlaying = true;
                ProjectInfo.BuildScenes.Clear();
                ProjectInfo.BuildScenes.Add(("Assets/Scenes/Loading.unity", ""));
                ProjectInfo.BuildScenes.Add(("Assets/Scenes/Main.unity", ""));

                PlayerLoopDriver.PrepareStartupScene("Assets/Scenes/Loading.unity");

                Assert.Equal(2, ProjectInfo.BuildScenes.Count);
                Assert.Equal(0, UnityEngine.SceneManagement.SceneUtility.GetBuildIndexByScenePath("Assets/Scenes/Loading.unity"));
                Assert.Equal(1, UnityEngine.SceneManagement.SceneUtility.GetBuildIndexByScenePath("Main"));
            }
            finally
            {
                ProjectInfo.BuildScenes.Clear();
                ProjectInfo.BuildScenes.AddRange(prevScenes);
                EditorSession.IsPlaying = prevPlaying;
                ProjectInfo.IsAndroidPlayer = prevAndroid;
            }
        }

        sealed class PreloadedSingletonFixture : ScriptableObject { }

        [Fact]
        public void PreloadPlayerAssets_LoadsConfiguredScriptableObjectForFindFirstObjectByType()
        {
            var prevRefs = new List<(string Guid, long FileId)>(UnityEditor.PlayerSettings.s_PreloadedRefs);
            var prevPreloaded = UnityEditor.PlayerSettings.s_Preloaded;
            const string guid = "aabbccddeeff00112233445566778899";
            const long fileId = 11400000;
            var fixture = ScriptableObject.CreateInstance<PreloadedSingletonFixture>();
            fixture.name = "PreloadedFixture";
            fixture.IsPersistentAsset = true;
            var loadedFile = new LoadedFile
            {
                Guid = guid,
                Path = "Assets/Settings/PreloadedFixture.asset",
                MainObject = fixture,
            };
            loadedFile.Objects[fileId] = fixture;
            try
            {
                AssetDatabaseRuntime.AddLoaded(loadedFile);
                UnityEditor.PlayerSettings.ClearPreloadedCache();
                UnityEditor.PlayerSettings.s_PreloadedRefs.Clear();
                UnityEditor.PlayerSettings.s_PreloadedRefs.Add((guid, fileId));
                // Include an invalid/missing entry to verify preloading stays resilient.
                UnityEditor.PlayerSettings.s_PreloadedRefs.Add(("00000000000000000000000000000000", 11400000));

                PlayerLoopDriver.PreloadPlayerAssets();

                Assert.NotNull(UnityEditor.PlayerSettings.s_Preloaded);
                Assert.Contains(fixture, UnityEditor.PlayerSettings.s_Preloaded);
                Assert.Same(fixture, UnityEngine.Object.FindFirstObjectByType<PreloadedSingletonFixture>());
            }
            finally
            {
                AssetDatabaseRuntime.EvictForDomainReload(guid);
                UnityEditor.PlayerSettings.s_PreloadedRefs.Clear();
                UnityEditor.PlayerSettings.s_PreloadedRefs.AddRange(prevRefs);
                UnityEditor.PlayerSettings.s_Preloaded = prevPreloaded;
                UnityEngine.Object.DestroyImmediate(fixture);
            }
        }

        static string FindRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "Cargo.toml"))
                    && Directory.Exists(Path.Combine(dir, "managed")))
                {
                    return dir;
                }
                dir = Path.GetDirectoryName(dir);
            }
            throw new InvalidOperationException("Could not locate Unbound repository root from " + AppContext.BaseDirectory);
        }

        [Fact]
        public void SharedMobileTrimRootsCoversBuiltInClassIdsAndIsReferencedByBothMobileHosts()
        {
            string root = FindRepoRoot();
            string sharedTrimRoots = Path.Combine(root, "managed", "TrimRoots.xml");
            Assert.True(File.Exists(sharedTrimRoots), "Expected shared managed/TrimRoots.xml to exist");
            Assert.False(
                File.Exists(Path.Combine(root, "managed", "Unbound.IosHost", "TrimRoots.xml")),
                "TrimRoots.xml must not be duplicated inside Unbound.IosHost");
            Assert.False(
                File.Exists(Path.Combine(root, "managed", "Unbound.AndroidHost", "TrimRoots.xml")),
                "TrimRoots.xml must not be duplicated inside Unbound.AndroidHost");

            var iosCsproj = XDocument.Load(Path.Combine(root, "managed", "Unbound.IosHost", "Unbound.IosHost.csproj"));
            var androidCsproj = XDocument.Load(Path.Combine(root, "managed", "Unbound.AndroidHost", "Unbound.AndroidHost.csproj"));
            Assert.Contains(
                iosCsproj.Descendants("TrimmerRootDescriptor").Select(e => e.Attribute("Include")?.Value),
                v => string.Equals(v, "../TrimRoots.xml", StringComparison.Ordinal));
            Assert.Contains(
                androidCsproj.Descendants("TrimmerRootDescriptor").Select(e => e.Attribute("Include")?.Value),
                v => string.Equals(v, "../TrimRoots.xml", StringComparison.Ordinal));

            var rootsDoc = XDocument.Load(sharedTrimRoots);
            var preservedCoreTypes = new HashSet<string>(
                rootsDoc
                    .Descendants("assembly")
                    .Where(a => string.Equals(a.Attribute("fullname")?.Value, "UnityEngine.CoreModule", StringComparison.Ordinal))
                    .Descendants("type")
                    .Select(t => t.Attribute("fullname")?.Value ?? ""),
                StringComparer.Ordinal);

            Assert.Contains("UnityEngine.AI.NavMeshAgent", preservedCoreTypes);
            Assert.Contains("UnityEngine.AI.NavMeshObstacle", preservedCoreTypes);
            Assert.Contains("UnityEngine.AI.OffMeshLink", preservedCoreTypes);
            Assert.Contains("UnityEngine.Playables.PlayableDirector", preservedCoreTypes);
            Assert.Contains("UnityEngine.LODGroup", preservedCoreTypes);
            Assert.Contains("Unbound.FrameworkCompat", preservedCoreTypes);
            Assert.Contains("Unbound.MonoAppDomain", preservedCoreTypes);
            Assert.Contains("Unbound.MonoType", preservedCoreTypes);

            var preserveModeByType = rootsDoc
                .Descendants("assembly")
                .Where(a => string.Equals(a.Attribute("fullname")?.Value, "UnityEngine.CoreModule", StringComparison.Ordinal))
                .Descendants("type")
                .ToDictionary(
                    t => t.Attribute("fullname")?.Value ?? "",
                    t => t.Attribute("preserve")?.Value ?? "",
                    StringComparer.Ordinal);
            Assert.Equal("all", preserveModeByType["UnityEngine.Transform"]);
            Assert.Equal("all", preserveModeByType["UnityEngine.RectTransform"]);
            Assert.Equal("all", preserveModeByType["UnityEngine.CanvasGroup"]);
            Assert.Equal("fields", preserveModeByType["Unity.Collections.NativeArray`1"]);
            Assert.Equal("fields", preserveModeByType["Unity.Collections.NativeArray`1/ReadOnly"]);
            Assert.Equal("fields", preserveModeByType["Unity.Collections.NativeSlice`1"]);
            Assert.Equal("fields", preserveModeByType["Unity.Collections.NativeArrayDispose"]);
            Assert.Equal("fields", preserveModeByType["Unity.Collections.NativeArrayDisposeJob"]);
            Assert.Equal("fields", preserveModeByType["Unity.Collections.LowLevel.Unsafe.AtomicSafetyHandle"]);
            Assert.Equal("fields", preserveModeByType["UnityEngine.Mesh/MeshDataArray"]);
            Assert.Equal("fields", preserveModeByType["UnityEngine.Jobs.TransformAccessArray"]);
            Assert.Equal("fields", preserveModeByType["Unity.Jobs.LowLevel.Unsafe.BatchQueryJob`2"]);
            Assert.Equal("fields", preserveModeByType["Unbound.Runtime.AsyncFileIO/RequestJob"]);
            Assert.Equal("fields", preserveModeByType["Unbound.Runtime.PhysicsBatchQueries/BatchJob`3"]);

            // Every non-wildcard preserve="fields" entry in UnityEngine.CoreModule must resolve to
            // a real CLR type in UnityEngine.CoreModule so typos never silently skip ILLink roots.
            var coreAsm = typeof(GameObject).Assembly;
            foreach (var kv in preserveModeByType)
            {
                if (kv.Key.Contains('*') || !string.Equals(kv.Value, "fields", StringComparison.Ordinal))
                    continue;
                string clrName = kv.Key.Replace('/', '+');
                Assert.True(
                    coreAsm.GetType(clrName) != null,
                    $"TrimRoots.xml UnityEngine.CoreModule preserve=\"fields\" type '{kv.Key}' (CLR '{clrName}') did not resolve");
            }
        }

        [Fact]
        public void AndroidDisplayInfoRpcPopulatesScreenWithoutWarningsAndRespectsVersionCache()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevIos = ProjectInfo.IsIosPlayer;
            var prevCall = Screen.s_DisplayCallForTests;
            var prevFrame = Screen.s_DisplayFrameForTests;
            var warnings = new List<string>();
            Application.LogCallback onLog = (msg, _, type) =>
            {
                if (type == LogType.Warning || type == LogType.Error || type == LogType.Exception)
                    warnings.Add(msg);
            };
            int rpcCalls = 0;
            try
            {
                ProjectInfo.IsAndroidPlayer = false;
                ProjectInfo.IsIosPlayer = false;
                Assert.True(Debug.isDebugBuild);

                ProjectInfo.IsAndroidPlayer = true;
                ProjectInfo.IsIosPlayer = false;
                Application.logMessageReceived += onLog;
                Screen.ResetDisplayForTests();
                Screen.ResetMobileDisplayMetricsForTests();
                Screen.s_DisplayFrameForTests = null;

                ulong currentVersion = 1;
                int width = 1080;
                int height = 2400;
                float dpi = 420f;

                Screen.s_DisplayCallForTests = (method, req) =>
                {
                    Assert.Equal("display-info", method);
                    rpcCalls++;
                    if (req.Contains("\"since\":" + currentVersion, StringComparison.Ordinal))
                        return "{\"version\":" + currentVersion + ",\"unchanged\":true}";
                    return "{"
                        + "\"version\":" + currentVersion + ","
                        + "\"available\":true,"
                        + "\"id\":0,"
                        + "\"dpi\":" + dpi + ","
                        + "\"infoRefreshRate\":{\"numerator\":60,\"denominator\":1},"
                        + "\"workArea\":[0,48," + width + "," + (height - 176) + "],"
                        + "\"name\":\"Android Display\","
                        + "\"width\":" + width + ","
                        + "\"height\":" + height + ","
                        + "\"refreshRate\":{\"numerator\":60,\"denominator\":1},"
                        + "\"scaleFactor\":2.625,"
                        + "\"modes\":[{\"width\":" + width + ",\"height\":" + height + ",\"refreshRate\":{\"numerator\":60,\"denominator\":1}}]"
                        + "}";
                };

                Screen.UpdateDisplayVersion(currentVersion);
                var res1 = Screen.currentResolution;
                Assert.Equal(1080, res1.width);
                Assert.Equal(2400, res1.height);
                Assert.Equal(420f, Screen.dpi);
                Assert.Equal("Android Display", Screen.mainWindowDisplayInfo.name);
                Assert.Single(Screen.resolutions);
                Assert.Equal(1, rpcCalls);

                // Subsequent reads at the same host display version hit the zero-RPC cache.
                _ = Screen.currentResolution;
                _ = Screen.dpi;
                _ = Screen.mainWindowDisplayInfo;
                Assert.Equal(1, rpcCalls);

                // Rotation bumps the host display version and refreshes cached Screen values.
                currentVersion = 2;
                width = 2400;
                height = 1080;
                Screen.UpdateDisplayVersion(currentVersion);
                var res2 = Screen.currentResolution;
                Assert.Equal(2400, res2.width);
                Assert.Equal(1080, res2.height);
                Assert.Equal(2, rpcCalls);
                Assert.Empty(warnings);
            }
            finally
            {
                Application.logMessageReceived -= onLog;
                Screen.s_DisplayCallForTests = prevCall;
                Screen.s_DisplayFrameForTests = prevFrame;
                Screen.ResetDisplayForTests();
                Screen.ResetMobileDisplayMetricsForTests();
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                ProjectInfo.IsIosPlayer = prevIos;
            }
        }

        [Fact]
        public void AndroidGpuIdentityPopulatesSystemInfoWithCustomMemorySize()
        {
            var gpuField = typeof(MachineIdentity).GetField("s_AndroidGpu", BindingFlags.Static | BindingFlags.NonPublic);
            object prevGpu = gpuField?.GetValue(null);
            try
            {
                MachineIdentity.SetAndroidGpu("Adreno (TM) 750", "Qualcomm", "Vulkan 1.3.268", 0x5143, 0x4305, 4096);
                Assert.Equal("Adreno (TM) 750", SystemInfo.graphicsDeviceName);
                Assert.Equal("Qualcomm", SystemInfo.graphicsDeviceVendor);
                Assert.Equal("Vulkan 1.3.268", SystemInfo.graphicsDeviceVersion);
                Assert.Equal(0x5143, SystemInfo.graphicsDeviceVendorID);
                Assert.Equal(0x4305, SystemInfo.graphicsDeviceID);
                Assert.Equal(4096, SystemInfo.graphicsMemorySize);

                // Fallback memory when 0 is supplied.
                MachineIdentity.SetAndroidGpu("Mali-G715", "ARM", "", 0x13B5, 0x9999, 0);
                Assert.Equal(1024, SystemInfo.graphicsMemorySize);
                Assert.Equal("OpenGL ES 3.0", SystemInfo.graphicsDeviceVersion);
            }
            finally
            {
                gpuField?.SetValue(null, prevGpu);
            }
        }

        [Fact]
        public void AndroidStandalonePlayerExposesUnityEngineFacadeAndGuardsReflection()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevIos = ProjectInfo.IsIosPlayer;
            var prevGetAttrs = ConsoleLogPath.s_GetAttributes;
            try
            {
                ProjectInfo.IsAndroidPlayer = false;
                ProjectInfo.IsIosPlayer = false;
                Assert.True(Debug.isDebugBuild);

                ProjectInfo.IsAndroidPlayer = true;
                ProjectInfo.IsIosPlayer = false;

                Assert.True(ProjectInfo.IsStandalonePlayer);
                Assert.Equal(RuntimePlatform.Android, Application.platform);
                Assert.False(Application.isEditor);
                Assert.True(Application.isMobilePlatform);
                Assert.False(Debug.isDebugBuild);

                var prevDebugOverride = Debug.s_IsDebugBuildOverride;
                try
                {
                    Debug.s_IsDebugBuildOverride = true;
                    Assert.True(Debug.isDebugBuild);
                }
                finally
                {
                    Debug.s_IsDebugBuildOverride = prevDebugOverride;
                }

                var assemblies = Unbound.MonoAppDomain.GetAssemblies(AppDomain.CurrentDomain);
                var facade = assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, "UnityEngine", StringComparison.Ordinal));
                Assert.NotNull(facade);
                var appType = facade.GetType("UnityEngine.Application");
                Assert.Equal(typeof(Application), appType);

                // MonoType.Resolve works when Assembly.GetCallingAssembly is unavailable (null caller).
                Assert.Equal(typeof(GameObject), Unbound.MonoType.Resolve(null, "UnityEngine.GameObject, UnityEngine.dll", false, false));

                // ConsoleLogPath survives POSIX getgroups() OverflowException under sandboxed mobile runtimes.
                ConsoleLogPath.s_GetAttributes = _ => throw new OverflowException("simulated getgroups overflow");
                string tempFile = Path.Combine(Path.GetTempPath(), $"unbound-android-log-{Guid.NewGuid():N}.log");
                File.WriteAllText(tempFile, "ok");
                try
                {
                    var resolved = ConsoleLogPath.Resolve(tempFile);
                    Assert.Equal(Path.GetFullPath(tempFile), resolved);
                }
                finally
                {
                    try { File.Delete(tempFile); } catch { }
                }
            }
            finally
            {
                ConsoleLogPath.s_GetAttributes = prevGetAttrs;
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                ProjectInfo.IsIosPlayer = prevIos;
            }
        }

        [Fact]
        public void Texture2D_StandaloneDropsNonReadableCpuCopiesWhileEditorKeepsThem()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevIos = ProjectInfo.IsIosPlayer;
            try
            {
                // Standalone Android player: Apply(makeNoLongerReadable: true) drops CPU pixel copies.
                ProjectInfo.IsAndroidPlayer = true;
                ProjectInfo.IsIosPlayer = false;
                var standaloneTex = new Texture2D(16, 16, TextureFormat.RGBA32, false);
                standaloneTex.Apply(false, makeNoLongerReadable: true);
                Assert.False(standaloneTex.isReadable);
                Assert.Equal(0L, standaloneTex.RawBytes);
                UnityEngine.Object.DestroyImmediate(standaloneTex);

                // Control: Editor mode retains raw bytes for byte-array GetRawTextureData parity.
                ProjectInfo.IsAndroidPlayer = false;
                ProjectInfo.IsIosPlayer = false;
                var editorTex = new Texture2D(16, 16, TextureFormat.RGBA32, false);
                editorTex.Apply(false, makeNoLongerReadable: true);
                Assert.False(editorTex.isReadable);
                Assert.Equal(16L * 16L * 4L, editorTex.RawBytes);
                UnityEngine.Object.DestroyImmediate(editorTex);
            }
            finally
            {
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                ProjectInfo.IsIosPlayer = prevIos;
            }
        }

        [Fact]
        public void MeshSerialized_DirectDecodeMatchesPositionsNormalsUnorm8ColorsUvsAndSubmeshes()
        {
            // Stream 0 stride = 36 bytes: pos(12, f32x3) + normal(12, f32x3) + color(4, unorm8x4) + uv0(8, f32x2).
            const int vCount = 3;
            const int stride = 36;
            var vBytes = new byte[vCount * stride];
            void WriteF32(int off, float v) => BitConverter.GetBytes(v).CopyTo(vBytes, off);
            // Vertex 0
            WriteF32(0, 1f); WriteF32(4, 2f); WriteF32(8, 3f);
            WriteF32(12, 0f); WriteF32(16, 1f); WriteF32(20, 0f);
            vBytes[24] = 10; vBytes[25] = 20; vBytes[26] = 30; vBytes[27] = 255;
            WriteF32(28, 0.25f); WriteF32(32, 0.75f);
            // Vertex 1
            WriteF32(36, 4f); WriteF32(40, 5f); WriteF32(44, 6f);
            WriteF32(48, 0f); WriteF32(52, 0f); WriteF32(56, 1f);
            vBytes[60] = 200; vBytes[61] = 100; vBytes[62] = 50; vBytes[63] = 128;
            WriteF32(64, 0.5f); WriteF32(68, 0.5f);
            // Vertex 2
            WriteF32(72, -1f); WriteF32(76, 0f); WriteF32(80, 2f);
            WriteF32(84, 1f); WriteF32(88, 0f); WriteF32(92, 0f);
            vBytes[96] = 255; vBytes[97] = 0; vBytes[98] = 127; vBytes[99] = 64;
            WriteF32(100, 1f); WriteF32(104, 0f);

            var idxBytes = new byte[6];
            BitConverter.GetBytes((ushort)0).CopyTo(idxBytes, 0);
            BitConverter.GetBytes((ushort)2).CopyTo(idxBytes, 2);
            BitConverter.GetBytes((ushort)1).CopyTo(idxBytes, 4);

            static YNode Chan(int stream, int offset, int format, int dim) => Map(
                ("stream", Scalar(stream.ToString())),
                ("offset", Scalar(offset.ToString())),
                ("format", Scalar(format.ToString())),
                ("dimension", Scalar(dim.ToString())));

            var body = Map(
                ("m_Name", Scalar("DirectDecodeMesh")),
                ("m_IsReadable", Scalar("1")),
                ("m_IndexFormat", Scalar("0")),
                ("m_IndexBuffer", new YNode { Kind = YKind.Scalar, RawBytes = idxBytes }),
                ("m_SubMeshes", Seq(Map(
                    ("firstByte", Scalar("0")),
                    ("indexCount", Scalar("3")),
                    ("topology", Scalar("0")),
                    ("baseVertex", Scalar("0"))))),
                ("m_VertexData", Map(
                    ("m_VertexCount", Scalar(vCount.ToString())),
                    ("_typelessdata", new YNode { Kind = YKind.Scalar, RawBytes = vBytes }),
                    ("m_Channels", Seq(
                        Chan(0, 0, 0, 3),   // Position
                        Chan(0, 12, 0, 3),  // Normal
                        Chan(0, 0, 0, 0),   // Tangent (absent)
                        Chan(0, 24, 2, 4),  // Color UNorm8
                        Chan(0, 28, 0, 2)   // UV0
                    )))));

            var mesh = new Mesh();
            Assert.True(mesh.ReadUnitySerialized(body));
            Assert.Equal(new[] { new Vector3(1, 2, 3), new Vector3(4, 5, 6), new Vector3(-1, 0, 2) }, mesh.vertices);
            Assert.Equal(new[] { Vector3.up, Vector3.forward, Vector3.right }, mesh.normals);
            Assert.Equal(new[]
            {
                new Color32(10, 20, 30, 255),
                new Color32(200, 100, 50, 128),
                new Color32(255, 0, 127, 64),
            }, mesh.colors32);
            Assert.Equal(new[] { new Vector2(0.25f, 0.75f), new Vector2(0.5f, 0.5f), new Vector2(1f, 0f) }, mesh.uv);
            Assert.Equal(new[] { 0, 2, 1 }, mesh.GetIndices(0));
            UnityEngine.Object.DestroyImmediate(mesh);
        }

        [Fact]
        public void Texture2D_StandaloneNonReadable_GetRawThrowsUnityException_CopyBlocksFallsBackToGpu_AndReadableClonesRawBytes()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevIos = ProjectInfo.IsIosPlayer;
            try
            {
                // 1. Standalone non-readable uncompressed texture: GetRawTextureData throws UnityException (not NRE).
                ProjectInfo.IsAndroidPlayer = true;
                ProjectInfo.IsIosPlayer = false;
                var standaloneUncomp = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                standaloneUncomp.Apply(false, makeNoLongerReadable: true);
                Assert.Throws<UnityException>(() => standaloneUncomp.GetRawTextureData());
                UnityEngine.Object.DestroyImmediate(standaloneUncomp);

                // 2. Standalone non-readable block-compressed texture whose GPU handle exists:
                //    CPU blocks dropped -> GetRawTextureData throws UnityException, CopyBlocks falls back to gpuCopy.
                var src = new Texture2D(4, 4, TextureFormat.DXT1, false);
                var dst = new Texture2D(4, 4, TextureFormat.DXT1, false);
                src.LoadRawTextureData(new byte[8]);
                dst.LoadRawTextureData(new byte[8]);
                src.m_NativeHandle = 1001;
                dst.m_NativeHandle = 1002;
                src.Apply(false, makeNoLongerReadable: true);
                dst.Apply(false, makeNoLongerReadable: true);
                Assert.Throws<UnityException>(() => src.GetRawTextureData());
                bool gpuCopied = false;
                Texture2D.CopyBlocks(src, 0, 0, 0, -1, -1, dst, 0, 0, 0, () => gpuCopied = true, allLevels: true);
                Assert.True(gpuCopied);
                src.m_NativeHandle = 0;
                dst.m_NativeHandle = 0;
                UnityEngine.Object.DestroyImmediate(src);
                UnityEngine.Object.DestroyImmediate(dst);

                // 3. Readable Texture2D loaded from YNode.RawBytes does not alias the cached node buffer.
                var cachedBytes = new byte[4 * 4 * 4];
                cachedBytes[0] = 0x11;
                cachedBytes[1] = 0x22;
                cachedBytes[2] = 0x33;
                cachedBytes[3] = 0xFF;
                var texBody = Map(
                    ("m_Name", Scalar("ReadableTex")),
                    ("m_Width", Scalar("4")),
                    ("m_Height", Scalar("4")),
                    ("m_TextureFormat", Scalar(((int)TextureFormat.RGBA32).ToString())),
                    ("m_MipCount", Scalar("1")),
                    ("m_IsReadable", Scalar("1")),
                    ("_typelessdata", new YNode { Kind = YKind.Scalar, RawBytes = cachedBytes }));
                var readable = new Texture2D(1, 1);
                readable.ReadSerialized(texBody, null);
                readable.LoadRawTextureData(new byte[4 * 4 * 4]);
                Assert.Equal(0x11, cachedBytes[0]);
                Assert.Equal(0x22, cachedBytes[1]);
                Assert.Equal(0x33, cachedBytes[2]);
                UnityEngine.Object.DestroyImmediate(readable);

                // 4. BuiltinReaders.HexArray decodes pre-decoded YNode.RawBytes directly.
                var rawU16 = new byte[] { 0x01, 0x00, 0x02, 0x01 };
                var decoded = (ushort[])BuiltinReaders.HexArray(rawU16, typeof(ushort));
                Assert.Equal(new ushort[] { 1, 258 }, decoded);
            }
            finally
            {
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                ProjectInfo.IsIosPlayer = prevIos;
            }
        }
        [Fact]
        public void Application_InternetReachability_UsesProviderOverride()
        {
            var prev = Application.InternetReachabilityProvider;
            try
            {
                Application.InternetReachabilityProvider = () => NetworkReachability.NotReachable;
                Assert.Equal(NetworkReachability.NotReachable, Application.internetReachability);
                Application.InternetReachabilityProvider = () => NetworkReachability.ReachableViaCarrierDataNetwork;
                Assert.Equal(NetworkReachability.ReachableViaCarrierDataNetwork, Application.internetReachability);
            }
            finally
            {
                Application.InternetReachabilityProvider = prev;
            }
        }

        [Fact]
        public void ScriptMessages_Validate_SkippedInStandalonePlayerAndRunsInEditor()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevIos = ProjectInfo.IsIosPlayer;
            var so = ScriptableObject.CreateInstance<OnValidateProbeSo>();
            try
            {
                // Control: Editor mode invokes OnValidate.
                ProjectInfo.IsAndroidPlayer = false;
                ProjectInfo.IsIosPlayer = false;
                Assert.True(Application.isEditor);
                ScriptMessages.Validate(so);
                Assert.Equal(1, so.ValidateCount);

                // Standalone Android player: Editor-only OnValidate must not run.
                ProjectInfo.IsAndroidPlayer = true;
                Assert.False(Application.isEditor);
                ScriptMessages.Validate(so);
                Assert.Equal(1, so.ValidateCount);
            }
            finally
            {
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                ProjectInfo.IsIosPlayer = prevIos;
                UnityEngine.Object.DestroyImmediate(so);
            }
        }

        sealed class OnValidateProbeSo : ScriptableObject
        {
            public int ValidateCount;
            void OnValidate() => ValidateCount++;
        }
    }
}
