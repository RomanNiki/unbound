using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEngine.LowLevel;
using Xunit;
using PL = UnityEngine.PlayerLoop;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class IosRuntimeParityTests
    {
        struct CustomEarlySystem { }
        struct CustomUpdateSystem { }
        struct CustomPostLateSystem { }

        [Fact]
        public void StandalonePlayerLoopInitializesMeasuredProfileAndRunsCustomDelegates()
        {
            var prevLoop = LowLevel.PlayerLoop.GetCurrentPlayerLoop();
            var prevPlaying = EditorSession.IsPlaying;
            var savedTime = new Dictionary<System.Reflection.FieldInfo, object>();
            foreach (var field in typeof(Time).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic))
                if (!field.IsInitOnly && !field.IsLiteral && field.FieldType.IsPrimitive) savedTime[field] = field.GetValue(null);
            var bootedField = typeof(PlayerLoopDriver).GetField("s_Booted", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var enteredField = typeof(PlayerLoopDriver).GetField("s_EnteredPlayMode", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var animEntryField = typeof(AnimationSystem).GetField("s_PlayModeEntry", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var prevBooted = bootedField?.GetValue(null);
            var prevEntered = enteredField?.GetValue(null);
            var prevAnimEntry = animEntryField?.GetValue(null);
            try
            {
                EditorSession.IsPlaying = true;
                Time.ResetForPlayMode();
                PlayerLoopDriver.EnsureInitializedForStandalone();

                var defaultLoop = LowLevel.PlayerLoop.GetDefaultPlayerLoop();
                Assert.NotNull(defaultLoop.subSystemList);
                Assert.True(defaultLoop.subSystemList.Length >= 8);

                var current = LowLevel.PlayerLoop.GetCurrentPlayerLoop();
                var log = new List<string>();
                for (int i = 0; i < current.subSystemList.Length; i++)
                {
                    var phase = current.subSystemList[i];
                    if (phase.type == typeof(PL.EarlyUpdate))
                    {
                        var list = new List<PlayerLoopSystem>(phase.subSystemList)
                        {
                            new PlayerLoopSystem { type = typeof(CustomEarlySystem), updateDelegate = () => log.Add("early") },
                        };
                        phase.subSystemList = list.ToArray();
                        current.subSystemList[i] = phase;
                    }
                    else if (phase.type == typeof(PL.Update))
                    {
                        var list = new List<PlayerLoopSystem>(phase.subSystemList)
                        {
                            new PlayerLoopSystem { type = typeof(CustomUpdateSystem), updateDelegate = () => log.Add("update") },
                        };
                        phase.subSystemList = list.ToArray();
                        current.subSystemList[i] = phase;
                    }
                    else if (phase.type == typeof(PL.PostLateUpdate))
                    {
                        var list = new List<PlayerLoopSystem>(phase.subSystemList)
                        {
                            new PlayerLoopSystem { type = typeof(CustomPostLateSystem), updateDelegate = () => log.Add("postlate") },
                        };
                        phase.subSystemList = list.ToArray();
                        current.subSystemList[i] = phase;
                    }
                }
                LowLevel.PlayerLoop.SetPlayerLoop(current);

                PlayerLoopDriver.StepStandaloneFrame(1.0 / 60.0);

                Assert.Equal(new[] { "early", "update", "postlate" }, log);
            }
            finally
            {
                foreach (var kv in savedTime) kv.Key.SetValue(null, kv.Value);
                if (bootedField != null && prevBooted != null) bootedField.SetValue(null, prevBooted);
                if (enteredField != null && prevEntered != null) enteredField.SetValue(null, prevEntered);
                if (animEntryField != null && prevAnimEntry != null) animEntryField.SetValue(null, prevAnimEntry);
                LowLevel.PlayerLoop.SetPlayerLoop(prevLoop);
                EditorSession.IsPlaying = prevPlaying;
            }
        }

        [Fact]
        public void IosTouchesDriveInputTouchesAndSimulatedMouseButtons()
        {
            bool prevSim = Input.simulateMouseWithTouches;
            try
            {
                Input.simulateMouseWithTouches = true;
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);

                var began = new[]
                {
                    new Touch { fingerId = 1, position = new Vector2(120f, 340f), phase = TouchPhase.Began },
                };
                Input.SetIosTouches(began);
                Assert.Equal(1, Input.touchCount);
                Assert.Equal(new Vector2(120f, 340f), Input.GetTouch(0).position);
                Assert.Equal(new Vector3(120f, 340f, 0f), Input.mousePosition);
                Assert.True(Input.GetMouseButton(0));
                Assert.True(Input.GetMouseButtonDown(0));
                Assert.False(Input.GetMouseButtonUp(0));

                var moved = new[]
                {
                    new Touch { fingerId = 1, position = new Vector2(150f, 360f), deltaPosition = new Vector2(30f, 20f), phase = TouchPhase.Moved },
                };
                Input.SetIosTouches(moved);
                Assert.True(Input.GetMouseButton(0));
                Assert.False(Input.GetMouseButtonDown(0));
                Assert.Equal(new Vector3(150f, 360f, 0f), Input.mousePosition);

                var ended = new[]
                {
                    new Touch { fingerId = 1, position = new Vector2(150f, 360f), phase = TouchPhase.Ended },
                };
                Input.SetIosTouches(ended);
                Assert.False(Input.GetMouseButton(0));
                Assert.False(Input.GetMouseButtonDown(0));
                Assert.True(Input.GetMouseButtonUp(0));

                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Assert.Equal(0, Input.touchCount);
                Assert.False(Input.GetMouseButton(0));
                Assert.False(Input.GetMouseButtonUp(0));
            }
            finally
            {
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Input.simulateMouseWithTouches = prevSim;
            }
        }

        [Fact]
        public void HeadlessAssetDatabaseImportAndRefreshWorkWithoutNativeConnection()
        {
            string prevProject = ProjectInfo.ProjectPath;
            string tmpProj = Path.Combine(Path.GetTempPath(), $"unbound-headless-adb-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(tmpProj, "Assets"));
            try
            {
                ProjectInfo.ProjectPath = tmpProj;
                UnityEditor.AssetDatabase.Invalidate();

                var mat = new Material(Shader.Find("Standard") ?? Shader.Create("Standard", 2000));
                UnityEditor.AssetDatabase.CreateAsset(mat, "Assets/HeadlessMat.mat");

                Assert.True(File.Exists(Path.Combine(tmpProj, "Assets", "HeadlessMat.mat")));
                Assert.True(File.Exists(Path.Combine(tmpProj, "Assets", "HeadlessMat.mat.meta")));

                string guid = UnityEditor.AssetDatabase.AssetPathToGUID("Assets/HeadlessMat.mat");
                Assert.Equal(32, guid.Length);

                // Refresh must succeed cleanly without Native.IsReady.
                UnityEditor.AssetDatabase.Refresh();
                Assert.Equal("Assets/HeadlessMat.mat", UnityEditor.AssetDatabase.GUIDToAssetPath(guid));
            }
            finally
            {
                ProjectInfo.ProjectPath = prevProject;
                UnityEditor.AssetDatabase.Invalidate();
                try { Directory.Delete(tmpProj, recursive: true); } catch { }
            }
        }

        class BeforeSceneLoadProbe : MonoBehaviour
        {
            public bool Started;
            public void Start() => Started = true;
        }

        [Fact]
        public void LoadPathBeforeSceneLoadKeepsCreatedNonDontDestroyOnLoadObjectsInInitialScene()
        {
            Unbound.Runtime.SceneRegistry.ResetToUntitled();
            try
            {
                BeforeSceneLoadProbe probe = null;
                GameObject created = null;
                var loaded = UnityEngine.SceneManagement.SceneManagerInternal.LoadPath(
                    "Assets/Scenes/Initial.unity",
                    playModeEntry: true,
                    documents: new System.Collections.Generic.List<Unbound.Runtime.YDocument>(),
                    hasDocuments: true,
                    playModeInitializers: false,
                    beforeSceneLoad: () =>
                    {
                        created = new GameObject("BeforeSceneLoadPlugin");
                        probe = created.AddComponent<BeforeSceneLoadProbe>();
                    });
                Assert.NotNull(created);
                Assert.NotNull(probe);
                Assert.True(created != null);
                Assert.Equal(loaded.handle, created.scene.handle);
                Unbound.Runtime.Lifecycle.RunPendingStarts();
                Assert.True(probe.Started);
            }
            finally
            {
                Unbound.Runtime.SceneRegistry.ResetToUntitled();
            }
        }

        [Fact]
        public void NativeAotSafeHexArrayAndStandaloneJobSystemWorkWithoutNativeApi()
        {
            var ints = (int[])Unbound.Runtime.BuiltinReaders.HexArray("010000002a000000", typeof(int));
            Assert.Equal(new[] { 1, 42 }, ints);

            Unbound.Runtime.Jobs.JobSystem.Flush();
            Assert.True(Unbound.Runtime.Jobs.JobSystem.ProcessorCount >= 1);
            Assert.True(Unbound.Runtime.Jobs.JobSystem.MaximumWorkers >= 1);
        }

        [Fact]
        public void StandaloneIosPlayerResolvesBuiltinResourcesAndKeepsEditorSessionFalse()
        {
            bool prevIos = ProjectInfo.IsIosPlayer;
            bool prevEditorPlaying = EditorSession.IsPlaying;
            try
            {
                ProjectInfo.IsIosPlayer = true;
                EditorSession.IsPlaying = false;

                Assert.False(Application.isEditor);
                Assert.True(Application.isMobilePlatform);
                Assert.True(Application.isPlaying);
                Assert.False(EditorSession.IsPlaying);

                var loaded = BuiltinSpriteData.LoadMaterial("0000000000000000f000000000000000", 10754, "Sprites-Default");
                Assert.NotNull(loaded);
                Assert.Equal("Sprites-Default", loaded.name);

                var particleTex = BuiltinSpriteData.LoadTexture("0000000000000000e000000000000000", 10300, "Default-Particle");
                Assert.NotNull(particleTex);
                Assert.Equal(64, particleTex.width);

                var sprite = BuiltinSpriteData.LoadSprite("0000000000000000f000000000000000", 10905, "UISprite");
                Assert.NotNull(sprite);
                Assert.Equal("UISprite", sprite.name);
            }
            finally
            {
                ProjectInfo.IsIosPlayer = prevIos;
                EditorSession.IsPlaying = prevEditorPlaying;
            }
        }

        [Fact]
        public void PInvokeCallbackPinnerEmitsPinHelperOnlyWhenEnabled()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"unbound-pinvoke-pin-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                string srcPath = Path.Combine(tmpDir, "NativePluginBridge.cs");
                File.WriteAllText(srcPath, """
                    using System.Runtime.InteropServices;

                    public static class NativePluginBridge
                    {
                        private delegate void Callback(string payload);

                        [DllImport("__Internal")]
                        private static extern void _RegisterCallback(Callback cb);

                        static NativePluginBridge()
                        {
                            _RegisterCallback(OnNativeEvent);
                            System.Delegate boxed = (Callback)OnNativeEvent;
                            _ = Marshal.GetFunctionPointerForDelegate(boxed);
                        }

                        private static void OnNativeEvent(string payload) { }
                    }
                    """);

                var bclSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    typeof(object).Assembly.Location,
                    typeof(System.Runtime.InteropServices.DllImportAttribute).Assembly.Location,
                    typeof(System.Collections.Generic.List<>).Assembly.Location,
                };
                string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
                string sysRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
                if (File.Exists(sysRuntime)) bclSet.Add(sysRuntime);
                var bclRefs = new List<string>(bclSet);

                var compiler = new Unbound.Compiler.CompilerService();
                var baseReq = new Unbound.Compiler.CompileRequest
                {
                    CacheDir = Path.Combine(tmpDir, "cache"),
                    LanguageVersion = "11.0",
                    BclReferences = bclRefs,
                    ProjectPath = tmpDir,
                    Assemblies = new List<Unbound.Compiler.AssemblySpec>
                    {
                        new Unbound.Compiler.AssemblySpec
                        {
                            Name = "TestNativeBridge",
                            Sources = new List<string> { srcPath },
                            NoEngineReferences = true,
                        },
                    },
                };

                baseReq.PinPinvokeCallbacks = false;
                var unpinned = compiler.Compile(baseReq);
                Assert.Equal(0, unpinned.Failed);
                string unpinnedDll = unpinned.Assemblies[0].Dll!;
                Assert.True(File.Exists(unpinnedDll));
                byte[] unpinnedBytes = File.ReadAllBytes(unpinnedDll);
                Assert.DoesNotContain("__UnboundIos", System.Text.Encoding.ASCII.GetString(unpinnedBytes));

                baseReq.PinPinvokeCallbacks = true;
                var pinned = compiler.Compile(baseReq);
                Assert.Equal(0, pinned.Failed);
                string pinnedDll = pinned.Assemblies[0].Dll!;
                Assert.True(File.Exists(pinnedDll));
                Assert.NotEqual(unpinnedDll, pinnedDll);
                byte[] pinnedBytes = File.ReadAllBytes(pinnedDll);
                Assert.Contains("__UnboundIos", System.Text.Encoding.ASCII.GetString(pinnedBytes));
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void PInvokeCallbackPinnerRewritesGenericDelegatesStructTypeOfAndMonoHash()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"unbound-pinvoke-gen-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                string srcPath = Path.Combine(tmpDir, "NativeInteropSample.cs");
                File.WriteAllText(srcPath, """
                    using System;
                    using System.Runtime.InteropServices;

                    public struct NativePayload
                    {
                        public int Flags;
                        public IntPtr Handle;
                    }

                    public ref struct LocalSpanWrapper
                    {
                        public int Length;
                    }

                    file struct FileLocalPayload
                    {
                        public int Value;
                    }

                    public static partial class NativeInteropSample
                    {
                        [DllImport("__Internal")]
                        private static extern void _InitLoader(Action<IntPtr, IntPtr> @event, Action<IntPtr> @params);

                        public static void Register(Action<IntPtr, IntPtr> ok, Action<IntPtr> err)
                        {
                            _InitLoader(ok, err);
                        }

                        public static IntPtr GetCallbackPtr(Action<IntPtr> cb)
                        {
                            return Marshal.GetFunctionPointerForDelegate(cb);
                        }

                        public static int PayloadSize()
                        {
                            _ = typeof(FileLocalPayload);
                            return Marshal.SizeOf(typeof(NativePayload));
                        }

                        public static int HashKey(string value)
                        {
                            return value.GetHashCode();
                        }

                        public static int? HashKeyNullable(string value)
                        {
                            return value?.GetHashCode();
                        }

                        public static Type LoadFacadeType(string asmName, string typeName)
                        {
                            var asm = System.Reflection.Assembly.Load(asmName);
                            return asm?.GetType(typeName);
                        }
                    }
                    """);

                string srcPath2 = Path.Combine(tmpDir, "SamplePart2.cs");
                File.WriteAllText(srcPath2, """
                    using System;
                    using System.Runtime.InteropServices;

                    public static partial class NativeInteropSample
                    {
                        [DllImport("__Internal")]
                        private static extern void _InitLoader(Action<IntPtr> singleCallback);

                        public static void RegisterSingle(Action<IntPtr> cb)
                        {
                            _InitLoader(cb);
                        }
                    }
                    """);

                var bclSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    typeof(object).Assembly.Location,
                    typeof(System.Runtime.InteropServices.DllImportAttribute).Assembly.Location,
                    typeof(List<>).Assembly.Location,
                };
                string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
                string sysRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
                if (File.Exists(sysRuntime)) bclSet.Add(sysRuntime);

                var compiler = new Unbound.Compiler.CompilerService();
                var req = new Unbound.Compiler.CompileRequest
                {
                    CacheDir = Path.Combine(tmpDir, "cache"),
                    LanguageVersion = "11.0",
                    BclReferences = new List<string>(bclSet),
                    ProjectPath = tmpDir,
                    PinPinvokeCallbacks = true,
                    Assemblies = new List<Unbound.Compiler.AssemblySpec>
                    {
                        new Unbound.Compiler.AssemblySpec
                        {
                            Name = "TestNativeInteropGen",
                            Sources = new List<string> { srcPath, srcPath2 },
                            NoEngineReferences = true,
                        },
                    },
                };

                var res = compiler.Compile(req);
                Assert.Equal(0, res.Failed);
                string dllPath = res.Assemblies[0].Dll!;
                Assert.True(File.Exists(dllPath));

                var asm = System.Reflection.Assembly.LoadFrom(dllPath);
                var sampleType = asm.GetType("NativeInteropSample")!;

                // 1. Synthesized non-generic delegate and wrapper must exist in __UnboundIos.
                Assert.NotNull(asm.GetType("__UnboundIos.__Del_0"));
                Assert.NotNull(asm.GetType("__UnboundIos.__Pin")!.GetMethod("__Wrap_0", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));

                // 2. Original generic-delegate [DllImport] overloads across partial files became managed wrappers
                //    forwarding to uniquely named non-generic externs (no per-file counter collision).
                var wrappers = sampleType.GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                Assert.Contains(wrappers, m => m.Name == "_InitLoader" && (m.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) == 0);
                var extern0 = sampleType.GetMethod("__UnboundExtern__InitLoader_0", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                var extern1 = sampleType.GetMethod("__UnboundExtern__InitLoader_1", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                Assert.NotNull(extern0);
                Assert.NotNull(extern1);
                Assert.NotEqual(0, (int)(extern0!.Attributes & System.Reflection.MethodAttributes.PinvokeImpl));
                Assert.NotEqual(0, (int)(extern1!.Attributes & System.Reflection.MethodAttributes.PinvokeImpl));

                // 3. Marshal.GetFunctionPointerForDelegate(Action<IntPtr>) succeeds and deduplicates equal callbacks.
                var getPtr = sampleType.GetMethod("GetCallbackPtr")!;
                Action<IntPtr> sharedCb = _ => { };
                IntPtr fp1 = (IntPtr)getPtr.Invoke(null, new object[] { sharedCb })!;
                IntPtr fp2 = (IntPtr)getPtr.Invoke(null, new object[] { sharedCb })!;
                Assert.NotEqual(IntPtr.Zero, fp1);
                Assert.Equal(fp1, fp2);

                // 4. Marshal.SizeOf(typeof(NativePayload)) succeeds via StructType<NativePayload>(), and
                //    file-local structs do not cause rewriter rollback.
                var sizeMethod = sampleType.GetMethod("PayloadSize")!;
                int sz = (int)sizeMethod.Invoke(null, null)!;
                Assert.True(sz >= 8);

                // 5. string.GetHashCode() and null-conditional s?.GetHashCode() redirect to deterministic inline
                //    __UnboundIos.__Pin.StringHash / StringHashNullable (matching Addressables catalog.bin).
                var hashMethod = sampleType.GetMethod("HashKey")!;
                int h = (int)hashMethod.Invoke(null, new object[] { "ContentCatalogData" })!;
                Assert.Equal(233015618, h);
                var hashNullableMethod = sampleType.GetMethod("HashKeyNullable")!;
                Assert.Equal(233015618, (int?)hashNullableMethod.Invoke(null, new object[] { "ContentCatalogData" }));
                Assert.Null((int?)hashNullableMethod.Invoke(null, new object?[] { null }));

                // 6. Assembly.Load(string) resolves Mono/facade assembly names cleanly.
                var loadFacade = sampleType.GetMethod("LoadFacadeType")!;
                var strType = (Type)loadFacade.Invoke(null, new object[] { "mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089", "System.String" })!;
                Assert.Equal(typeof(string), strType);

                // 7. __UnboundIos.__Pin.Keep<T> canonicalizes distinct equal delegates to the same
                //    rooted instance so NativeAOT's reference-keyed reverse-P/Invoke thunk cache
                //    never allocates an unrooted thunk for repeated method-group P/Invoke calls.
                var keepOpen = asm.GetType("__UnboundIos.__Pin")!
                    .GetMethod("Keep", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var keepAction = keepOpen.MakeGenericMethod(typeof(Action<int>));
                static void StaticCallback(int v) { _ = v; }
                var d1 = new Action<int>(StaticCallback);
                var d2 = new Action<int>(StaticCallback);
                Assert.NotSame(d1, d2);
                var k1 = (Action<int>)keepAction.Invoke(null, new object[] { d1 })!;
                var k2 = (Action<int>)keepAction.Invoke(null, new object[] { d2 })!;
                Assert.Same(d1, k1);
                Assert.Same(k1, k2);
                Assert.NotSame(d2, k2);
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public unsafe void StandaloneNativeAudioBackendGuardsUnimplementedRpcPathsAndRoutesAudioRpcs()
        {
            var prevOverride = Native.CallOverride;
            var prevBackend = AudioBackend.Current;
            var calls = new List<(string Method, string Request)>();
            try
            {
                Native.CallOverride = (method, req) =>
                {
                    calls.Add((method, req));
                    return method switch
                    {
                        "audio-settings" => "{\"project\":{\"volume\":1.0,\"rolloffScale\":1.0,\"dopplerFactor\":1.0,\"speakerMode\":2,\"sampleRate\":0,\"dspBufferSize\":512,\"virtualVoices\":512,\"realVoices\":32,\"disableAudio\":false,\"spatializerPlugin\":\"\",\"ambisonicDecoderPlugin\":\"\"},\"configuration\":{\"speakerMode\":2,\"dspBufferSize\":512,\"sampleRate\":48000,\"numRealVoices\":32,\"numVirtualVoices\":512},\"device\":true,\"driverCapabilities\":2,\"activeSpeakerMode\":2}",
                        "audio-load-clip" => "{\"ok\":true}",
                        "audio-unload-clip" => "{\"unloaded\":true}",
                        "audio-reset" => "{\"ok\":true}",
                        _ => null,
                    };
                };

                var backend = new NativeAudioBackend();

                // Desktop-only RPC paths must return safe defaults instead of calling Native.Call / reflection JSON.
                Assert.Empty(backend.MicrophoneDevices());
                backend.MicrophoneGetDeviceCaps("", out int minFreq, out int maxFreq);
                Assert.Equal(0, minFreq);
                Assert.Equal(0, maxFreq);
                Assert.False(backend.MicrophoneStart("", false, 1, 44100, 1, out int ch, out int fr, out string err));
                Assert.Equal(0, ch);
                Assert.Equal(0, fr);
                Assert.False(string.IsNullOrEmpty(err));
                backend.MicrophoneEnd("");
                Assert.Empty(backend.SpatializerPluginNames());
                Assert.Equal("", backend.SpatializerPluginName());
                Assert.False(backend.SetSpatializerPluginName("Test"));
                Assert.Empty(backend.MixerEffectNames());
                Assert.Null(backend.MixerEffectParams("Echo"));
                Assert.False(backend.MixerEffectCanBeSidechainTarget("Echo"));
                Assert.Empty(calls);

                // Standalone audio RPCs use reflection-free JSON over Native.CallOverride.
                var cfg = backend.Configuration;
                Assert.Equal(512, cfg.dspBufferSize);
                Assert.Equal(48000, cfg.sampleRate);
                Assert.True(backend.LoadClipData(42));
                Assert.True(backend.UnloadClipData(42));
                Assert.True(backend.Reset(cfg));
                Assert.Equal(4, calls.Count);
                Assert.Equal("audio-settings", calls[0].Method);
                Assert.Equal("audio-load-clip", calls[1].Method);
                Assert.Equal("audio-unload-clip", calls[2].Method);
                Assert.Equal("audio-reset", calls[3].Method);
            }
            finally
            {
                Native.CallOverride = prevOverride;
                AudioBackend.Use(prevBackend);
            }
        }
    }

    [Collection("EditorState")]
    public class IosPackedResourcesTests
    {
        [Fact]
        public void PackedResourcesLoadLoadAllAndLoadAsyncWorkWithoutNativeConnection()
        {
            var prevFinder = Resources.PackedFinder;
            var prevInfo = AssetDatabaseRuntime.InfoOverride;
            AssetDatabaseRuntime.Importers.TryGetValue("text", out var prevTextImporter);
            string tmpDir = Path.Combine(Path.GetTempPath(), $"unbound-ios-res-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            string configFile = Path.Combine(tmpDir, "config.txt");
            string itemFile = Path.Combine(tmpDir, "item.txt");
            File.WriteAllText(configFile, "hello-packed-resources");
            File.WriteAllText(itemFile, "nested-item");

            string guidConfig = Guid.NewGuid().ToString("N");
            string guidItem = Guid.NewGuid().ToString("N");
            try
            {
                var table = new List<(string ResPath, string Guid, string AssetPath, string File)>
                {
                    ("Config/Main", guidConfig, "Assets/Resources/Config/Main.txt", configFile),
                    ("Config/Sub/Item", guidItem, "Assets/Resources/Config/Sub/Item.txt", itemFile),
                };

                Resources.PackedFinder = (query, folder) =>
                {
                    var found = new List<(string, string)>();
                    string prefix = string.IsNullOrEmpty(query) ? "" : query + "/";
                    foreach (var row in table)
                    {
                        if (!folder)
                        {
                            if (string.Equals(row.ResPath, query, StringComparison.OrdinalIgnoreCase))
                                found.Add((row.Guid, row.AssetPath));
                        }
                        else if (string.IsNullOrEmpty(query)
                            || string.Equals(row.ResPath, query, StringComparison.OrdinalIgnoreCase)
                            || row.ResPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add((row.Guid, row.AssetPath));
                        }
                    }
                    return found;
                };

                AssetDatabaseRuntime.InfoOverride = guid =>
                {
                    foreach (var row in table)
                    {
                        if (string.Equals(row.Guid, guid, StringComparison.OrdinalIgnoreCase))
                        {
                            return new AssetDatabaseRuntime.AssetInfo
                            {
                                Guid = row.Guid,
                                Path = row.AssetPath,
                                File = row.File,
                                Kind = "text",
                            };
                        }
                    }
                    throw new InvalidOperationException("not found: " + guid);
                };

                AssetDatabaseRuntime.Importers["text"] = info =>
                {
                    var textAsset = new TextAsset(info.File, Path.GetFileNameWithoutExtension(info.Path), new FileInfo(info.File).Length);
                    var lf = new LoadedFile { MainObject = textAsset };
                    lf.Objects[4900000] = textAsset;
                    return lf;
                };

                var loaded = Resources.Load<TextAsset>("Config/Main");
                Assert.NotNull(loaded);
                Assert.Equal("hello-packed-resources", loaded.text);

                // Missing resource returns null cleanly instead of throwing native-not-connected.
                Assert.Null(Resources.Load<TextAsset>("Does/Not/Exist"));

                var all = Resources.LoadAll<TextAsset>("Config");
                Assert.Equal(2, all.Length);

                var req = Resources.LoadAsync<TextAsset>("Config/Sub/Item");
                Assert.NotNull(req);
                var asyncAsset = Assert.IsType<TextAsset>(req.asset);
                Assert.Equal("nested-item", asyncAsset.text);
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(guidConfig);
                AssetDatabaseRuntime.Invalidate(guidItem);
                Resources.PackedFinder = prevFinder;
                AssetDatabaseRuntime.InfoOverride = prevInfo;
                if (prevTextImporter != null) AssetDatabaseRuntime.Importers["text"] = prevTextImporter;
                else AssetDatabaseRuntime.Importers.Remove("text");
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        sealed class QuitSpyBehaviour : MonoBehaviour
        {
            public List<string> Events;
            void OnApplicationQuit() => Events?.Add("OnApplicationQuit");
        }

        [Fact]
        public void StandalonePlayerQuitFiresApplicationCallbacksWithoutEditorPlayModeEvents()
        {
            bool prevIos = ProjectInfo.IsIosPlayer;
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevEditorPlaying = EditorSession.IsPlaying;
            var events = new List<string>();
            Action onAppQuit = () => events.Add("Application.quitting");
            Action onEditorQuit = () => events.Add("EditorApplication.quitting");
            Action<UnityEditor.PlayModeStateChange> onPlayMode = s => events.Add("PlayMode:" + s);
            GameObject go = null;
            try
            {
                ProjectInfo.IsIosPlayer = true;
                ProjectInfo.IsAndroidPlayer = false;
                EditorSession.IsPlaying = false;

                go = new GameObject("StandaloneQuitSpy");
                var spy = go.AddComponent<QuitSpyBehaviour>();
                spy.Events = events;

                Application.quitting += onAppQuit;
                UnityEditor.EditorApplication.quitting += onEditorQuit;
                UnityEditor.EditorApplication.playModeStateChanged += onPlayMode;

                PlayerLoopDriver.RaiseQuitCallbacks(false);
                PlayerLoopDriver.FinishQuit(
                    editorExit: false,
                    savePreferences: () => events.Add("savePreferences"),
                    shutdownPlugins: () => events.Add("shutdownPlugins"),
                    saveAssets: () => events.Add("saveAssets"),
                    leftPlayMode: false);

                Assert.Contains("OnApplicationQuit", events);
                Assert.Contains("Application.quitting", events);
                Assert.Contains("savePreferences", events);
                Assert.Contains("shutdownPlugins", events);
                Assert.DoesNotContain("EditorApplication.quitting", events);
                Assert.DoesNotContain("PlayMode:ExitingPlayMode", events);
                Assert.DoesNotContain("PlayMode:EnteredEditMode", events);
                Assert.DoesNotContain("saveAssets", events);
            }
            finally
            {
                Application.quitting -= onAppQuit;
                UnityEditor.EditorApplication.quitting -= onEditorQuit;
                UnityEditor.EditorApplication.playModeStateChanged -= onPlayMode;
                Application.Internal_PlayModeStarting();
                if (go != null) Object.DestroyImmediate(go);
                ProjectInfo.IsIosPlayer = prevIos;
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                EditorSession.IsPlaying = prevEditorPlaying;
            }
        }

        [Fact]
        public void StandalonePlayerGeneratesInstallationIdWhileEditorSessionIsFalse()
        {
            bool prevIos = ProjectInfo.IsIosPlayer;
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevEditorPlaying = EditorSession.IsPlaying;
            var idField = typeof(UnityEngine.Identifiers.Identifiers).GetField(
                "s_Id",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            object prevId = idField?.GetValue(null);
            string prevPref = PlayerPrefs.GetString(UnityEngine.Identifiers.Identifiers.PreferenceKey, "");
            try
            {
                idField?.SetValue(null, null);
                PlayerPrefs.DeleteKey(UnityEngine.Identifiers.Identifiers.PreferenceKey);

                ProjectInfo.IsIosPlayer = true;
                ProjectInfo.IsAndroidPlayer = false;
                EditorSession.IsPlaying = false;

                string id = UnityEngine.Identifiers.Identifiers.installationId;
                Assert.False(string.IsNullOrEmpty(id));
                Assert.True(Guid.TryParse(id, out _));
            }
            finally
            {
                if (string.IsNullOrEmpty(prevPref))
                    PlayerPrefs.DeleteKey(UnityEngine.Identifiers.Identifiers.PreferenceKey);
                else
                    PlayerPrefs.SetString(UnityEngine.Identifiers.Identifiers.PreferenceKey, prevPref);
                idField?.SetValue(null, prevId);
                ProjectInfo.IsIosPlayer = prevIos;
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                EditorSession.IsPlaying = prevEditorPlaying;
            }
        }

        [Fact]
        public void AudioMixerGroupDspConfigurationJsonSerializesWithoutReflection()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var mixer = new UnityEditor.Audio.AudioMixerController { name = "TestMixer" };
            var master = new UnityEditor.Audio.AudioMixerGroupController(mixer)
            {
                name = "Master",
                m_Handle = 42UL,
            };
            mixer.m_MasterGroup = master;

            var lowpass = new AudioMixerEffectData { m_EffectName = "Lowpass", m_EffectId = "lp-1" };
            var reverb = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.SfxReverb, m_EffectId = "rev-1" };
            var comp = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.Compressor, m_EffectId = "cmp-1" };
            var eq = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.ParamEq, m_EffectId = "eq-1" };
            var flange = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.Flange, m_EffectId = "flg-1" };
            var chorus = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.Chorus, m_EffectId = "chr-1" };
            var dist = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.Distortion, m_EffectId = "dst-1" };
            var duck = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.DuckVolume, m_EffectId = "dck-1" };
            var pitch = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.PitchShifter, m_EffectId = "pch-1" };
            var norm = new AudioMixerEffectData { m_EffectName = AudioMixerEffectData.Normalize, m_EffectId = "nrm-1" };
            var atten = new AudioMixerEffectData { m_EffectName = "Attenuation", m_EffectId = "att-1" };
            master.m_Effects.AddRange(new[] { lowpass, reverb, comp, eq, flange, chorus, dist, duck, pitch, norm, atten });

            string json = master.DspConfigurationJson();
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal(42UL, root.GetProperty("handle").GetUInt64());
            Assert.Equal(42UL, root.GetProperty("mixer").GetUInt64());
            Assert.Equal(0UL, root.GetProperty("parent").GetUInt64());
            var effects = root.GetProperty("effects");
            Assert.Equal(11, effects.GetArrayLength());
            Assert.Equal("lp-1", effects[0].GetProperty("id").GetString());
            Assert.Equal("Lowpass", effects[0].GetProperty("kind").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Object, effects[1].GetProperty("sfx").ValueKind);
            Assert.Equal(5000f, effects[1].GetProperty("sfx").GetProperty("hfReference").GetSingle());
            Assert.Equal(System.Text.Json.JsonValueKind.Object, effects[2].GetProperty("compressor").ValueKind);
            Assert.Equal(50f, effects[2].GetProperty("compressor").GetProperty("attack").GetSingle());
            Assert.Equal(System.Text.Json.JsonValueKind.Object, effects[3].GetProperty("eq").ValueKind);
            Assert.Equal(8000f, effects[3].GetProperty("eq").GetProperty("center").GetSingle());
            Assert.Equal(System.Text.Json.JsonValueKind.Object, effects[4].GetProperty("flange").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Object, effects[5].GetProperty("chorus").ValueKind);
            Assert.Equal(40f, effects[5].GetProperty("chorus").GetProperty("delay").GetSingle());
            Assert.Equal(0.5f, effects[6].GetProperty("distortion").GetSingle());
            Assert.Equal(System.Text.Json.JsonValueKind.Object, effects[7].GetProperty("duck").ValueKind);
            Assert.Equal(-10f, effects[7].GetProperty("duck").GetProperty("threshold").GetSingle());
            Assert.Equal(System.Text.Json.JsonValueKind.Object, effects[8].GetProperty("pitchShifter").ValueKind);
            Assert.Equal(1024, effects[8].GetProperty("pitchShifter").GetProperty("fft_size").GetInt32());
            Assert.Equal(0, effects[8].GetProperty("pitchShifter").GetProperty("max_channels").GetInt32());
            Assert.Equal(System.Text.Json.JsonValueKind.Object, effects[9].GetProperty("normalize").ValueKind);
            Assert.Equal(5000f, effects[9].GetProperty("normalize").GetProperty("fade").GetSingle());
            Assert.True(effects[10].GetProperty("gainImmediate").GetBoolean());
        }

        [Fact]
        public void RegisterStandaloneScriptPopulatesReverseGuidLookup()
        {
            const string guid = "fedcba9876543210fedcba9876543210";
            var type = typeof(QuitSpyBehaviour);
            var asm = type.Assembly;
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var assemblies = (List<System.Reflection.Assembly>)typeof(GameDomain).GetField("s_Assemblies", flags)!.GetValue(null)!;
            var byGuid = (Dictionary<string, Type>)typeof(GameDomain).GetField("s_ScriptsByGuid", flags)!.GetValue(null)!;
            var byScript = (Dictionary<Type, string>)typeof(GameDomain).GetField("s_GuidByScript", flags)!.GetValue(null)!;
            bool hadAsm = assemblies.Contains(asm);
            bool hadGuid = byGuid.TryGetValue(guid, out var prevType);
            bool hadScript = byScript.TryGetValue(type, out var prevGuid);
            try
            {
                GameDomain.RegisterStandaloneScript(guid, type);
                Assert.Equal(type, GameDomain.ResolveScript(guid, 11500000));
                Assert.Equal(guid, GameDomain.GuidOfScript(type));
            }
            finally
            {
                if (hadGuid) byGuid[guid] = prevType!;
                else byGuid.Remove(guid);
                if (hadScript) byScript[type] = prevGuid!;
                else byScript.Remove(type);
                if (!hadAsm) assemblies.Remove(asm);
            }
        }

        [Fact]
        public void SetIosGpuPopulatesSystemInfoMetalDeviceIdentity()
        {
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var gpuField = typeof(MachineIdentity).GetField("s_AndroidGpu", flags)!;
            var prev = gpuField.GetValue(null);
            try
            {
                MachineIdentity.SetIosGpu("Apple M4 GPU", "Apple", "Metal", 0x106B, 0x0042, 4096);
                Assert.Equal("Apple M4 GPU", SystemInfo.graphicsDeviceName);
                Assert.Equal("Apple", SystemInfo.graphicsDeviceVendor);
                Assert.Equal("Metal", SystemInfo.graphicsDeviceVersion);
                Assert.Equal(0x106B, SystemInfo.graphicsDeviceVendorID);
                Assert.Equal(0x0042, SystemInfo.graphicsDeviceID);
                Assert.Equal(4096, SystemInfo.graphicsMemorySize);
            }
            finally
            {
                gpuField.SetValue(null, prev);
            }
        }
    }
}
