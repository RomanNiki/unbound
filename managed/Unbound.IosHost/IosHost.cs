using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.iOS;

namespace Unbound.IosHost
{
    /// <summary>Native device and screen metrics collected from UIKit/UIDevice at boot.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct IosDeviceMetrics
    {
        public byte* SystemVersionUtf8;
        public byte* MachineModelUtf8;
        public byte* VendorIdentifierUtf8;
        public int LowPowerMode;
        public int IosAppOnMac;
        public int RunsOnSimulator;
        public int ScreenWidth;
        public int ScreenHeight;
        public float ScreenDpi;
        public float SafeAreaX;
        public float SafeAreaY;
        public float SafeAreaWidth;
        public float SafeAreaHeight;
        public int ScreenOrientation;
        public IosCutoutRect* Cutouts;
        public int CutoutCount;
    }

    /// <summary>A single active UITouch forwarded from UnityMetalView.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IosTouchPoint
    {
        public int FingerId;
        public float PosX;
        public float PosY;
        public float RawPosX;
        public float RawPosY;
        public float DeltaX;
        public float DeltaY;
        public float DeltaTime;
        public int TapCount;
        public int Phase;
        public float Pressure;
        public float MaxPressure;
        public float Radius;
        public float RadiusVariance;
        public int TouchType;
    }

    /// <summary>A display cutout rectangle in Unity bottom-left pixel coordinates.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IosCutoutRect
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
    }

    /// <summary>Per-frame screen, power, and touch state passed on each CADisplayLink tick.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct IosFrameState
    {
        public int ScreenWidth;
        public int ScreenHeight;
        public float ScreenDpi;
        public float SafeAreaX;
        public float SafeAreaY;
        public float SafeAreaWidth;
        public float SafeAreaHeight;
        public int ScreenOrientation;
        public int LowPowerMode;
        public IosTouchPoint* Touches;
        public int TouchCount;
        public IosCutoutRect* Cutouts;
        public int CutoutCount;
    }

    /// <summary>Compile-time AOT script registry populated by the generated partial file.</summary>
    internal static partial class IosScriptRegistry
    {
        internal static readonly Dictionary<string, Type> ByGuid = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        internal static readonly Dictionary<string, Type> ByFullName = new Dictionary<string, Type>(StringComparer.Ordinal);
        internal static readonly List<(RuntimeInitializeLoadType LoadType, Action Callback)> Initializers =
            new List<(RuntimeInitializeLoadType, Action)>();

        static partial void RegisterGenerated();

        internal static void Initialize()
        {
            ByGuid.Clear();
            ByFullName.Clear();
            Initializers.Clear();
            RegisterGenerated();
        }

        internal static void Register(string guid, string fullName, Type type, int executionOrder = 0)
        {
            if (type == null) return;
            GameDomain.RegisterStandaloneAssembly(type.Assembly);
            if (!string.IsNullOrEmpty(guid))
            {
                ByGuid[guid] = type;
                GameDomain.RegisterStandaloneScript(guid, type);
            }
            if (!string.IsNullOrEmpty(fullName)) ByFullName[fullName] = type;
            if (!string.IsNullOrEmpty(type.FullName)) ByFullName[type.FullName] = type;
            if (executionOrder != 0) ScriptMessages.SetExecutionOrder(type, executionOrder);
        }

        internal static void RegisterInitializer(RuntimeInitializeLoadType loadType, Action callback)
        {
            if (callback != null) Initializers.Add((loadType, callback));
        }

        internal static void RunInitializers(RuntimeInitializeLoadType loadType)
        {
            for (int i = 0; i < Initializers.Count; i++)
            {
                if (Initializers[i].LoadType != loadType) continue;
                try
                {
                    Initializers[i].Callback();
                }
                catch (Exception e)
                {
                    try
                    {
                        Debug.LogException(e);
                    }
                    catch (Exception logErr)
                    {
                        IosHost.LogDirect(LogType.Exception, $"Unbound iOS initializer exception: {e} (logging failed: {logErr})");
                    }
                }
            }
        }

        internal static Type Resolve(string guid, string fullName, string assemblyName)
        {
            if (!string.IsNullOrEmpty(guid) && ByGuid.TryGetValue(guid, out var byGuid))
                return byGuid;
            if (!string.IsNullOrEmpty(fullName) && ByFullName.TryGetValue(fullName, out var byName))
                return byName;
            if (!string.IsNullOrEmpty(fullName) && !string.IsNullOrEmpty(assemblyName))
            {
                var t = Type.GetType($"{fullName}, {assemblyName}", throwOnError: false);
                if (t != null) return t;
            }
            if (!string.IsNullOrEmpty(fullName))
                return Type.GetType(fullName, throwOnError: false);
            return null;
        }
    }

    /// <summary>NativeAOT C ABI entry points called from libunbound_ios.a and UnityAppController.</summary>
    public static unsafe class IosHost
    {
        const int LifecycleDidFinishLaunching = 0;
        const int LifecycleDidBecomeActive = 1;
        const int LifecycleWillResignActive = 2;
        const int LifecycleDidEnterBackground = 3;
        const int LifecycleWillEnterForeground = 4;
        const int LifecycleWillTerminate = 5;
        const int LifecycleOpenUrl = 6;
        const int LifecycleContinueUserActivity = 7;
        const int LifecycleMemoryWarning = 8;

        [DllImport("__Internal")]
        static extern void unbound_ios_managed_log(int level, byte* utf8, int length);

        [DllImport("__Internal")]
        static extern void unbound_ios_free_buffer(NativeBuffer buffer);

        [DllImport("__Internal")]
        static extern NativeBuffer unbound_ios_alloc_buffer(byte* src, int length);

        [DllImport("__Internal")]
        static extern int unbound_ios_call(byte* method, int methodLen, byte* req, int reqLen, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern int unbound_ios_call_binary(
            byte* method, int methodLen,
            byte* req, int reqLen,
            byte* blob, long blobLen,
            NativeBuffer* outJson, NativeBuffer* outBlob);

        [DllImport("__Internal")]
        static extern int unbound_ios_texture_decode_blocks(
            int format, uint width, uint height, uint flags,
            byte* blocks, long blocksLen, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern int unbound_ios_decode_block_texel(int format, byte* block, uint index, float* output);

        [DllImport("__Internal")]
        static extern int unbound_ios_image_encode(int encoding, int quality, byte* pixels, int width, int height, int isFloat, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern int unbound_ios_load_documents(byte* key, int keyLen, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern void* unbound_ios_jobs_api();

        [DllImport("__Internal")]
        static extern void* unbound_ios_world_api();

        [DllImport("__Internal")]
        static extern int unbound_ios_font_glyph(ulong font, uint codepoint, float size, int style, GlyphInfo* outInfo, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern uint unbound_ios_font_glyph_index(ulong font, uint codepoint);

        [DllImport("__Internal")]
        static extern int unbound_ios_font_render_glyph(ulong font, uint glyph, int pixelSize, int loadFlags, int renderMode, int padding, TextCoreGlyphInfo* outInfo, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern int unbound_ios_decode_image(
            byte* data,
            int dataLen,
            int* outWidth,
            int* outHeight,
            int* outIsJpeg,
            byte** outPixels,
            int* outPixelsLen);

        [DllImport("__Internal")]
        static extern void unbound_ios_free_bytes(byte* ptr);

        [DllImport("__Internal")]
        static extern void unbound_ios_vibrate();

        [DllImport("__Internal")]
        static extern void unbound_ios_set_target_frame_rate(int fps);

        [DllImport("__Internal")]
        static extern ulong unbound_ios_display_version();

        static bool s_Booted;
        static string s_DataDir = "";
        static readonly Rect[] s_CutoutScratch = new Rect[4];
        static readonly Rect[] s_LastCutouts = new Rect[4];
        static readonly Touch[] s_TouchScratch = new Touch[16];
        static int s_LastScreenWidth = -1;
        static int s_LastScreenHeight = -1;
        static float s_LastScreenDpi = -1f;
        static Rect s_LastSafeArea;
        static int s_LastOrientation = -1;
        static int s_LastCutoutCount = -1;
        static int s_LastLowPowerMode = -1;
        static int s_LastTargetFrameRate = int.MinValue;
        static ulong s_LastDisplayVersion;

        [UnmanagedCallersOnly]
        static void ForwardLog(int level, byte* utf8, int length) =>
            unbound_ios_managed_log(level, utf8, length);

        [UnmanagedCallersOnly]
        static void FreeBufferTrampoline(NativeBuffer buffer) =>
            unbound_ios_free_buffer(buffer);

        [UnmanagedCallersOnly]
        static int CallTrampoline(byte* method, int methodLen, byte* req, int reqLen, NativeBuffer* outBuf) =>
            unbound_ios_call(method, methodLen, req, reqLen, outBuf);

        [UnmanagedCallersOnly]
        static int CallBinaryTrampoline(
            byte* method, int methodLen,
            byte* req, int reqLen,
            byte* blob, long blobLen,
            NativeBuffer* outJson, NativeBuffer* outBlob) =>
            unbound_ios_call_binary(method, methodLen, req, reqLen, blob, blobLen, outJson, outBlob);

        [UnmanagedCallersOnly]
        static int TextureDecodeBlocksTrampoline(
            int format, uint width, uint height, uint flags,
            byte* blocks, long blocksLen, NativeBuffer* outBuf) =>
            unbound_ios_texture_decode_blocks(format, width, height, flags, blocks, blocksLen, outBuf);

        [UnmanagedCallersOnly]
        static int DecodeBlockTexelTrampoline(int format, byte* block, uint index, float* output) =>
            unbound_ios_decode_block_texel(format, block, index, output);

        [UnmanagedCallersOnly]
        static int ImageEncodeTrampoline(int encoding, int quality, byte* pixels, int width, int height, int isFloat, NativeBuffer* outBuf) =>
            unbound_ios_image_encode(encoding, quality, pixels, width, height, isFloat, outBuf);

        [UnmanagedCallersOnly]
        static int LoadDocumentsTrampoline(byte* key, int keyLen, NativeBuffer* outBuf) =>
            unbound_ios_load_documents(key, keyLen, outBuf);

        [UnmanagedCallersOnly]
        static int ImageDecodeTrampoline(byte* bytes, int length, int* width, int* height, int* isJpeg, NativeBuffer* outBuf)
        {
            if (outBuf == null) return 0;
            *outBuf = default;
            if (bytes == null || length <= 0) return 0;
            byte* raw = null;
            int w = 0, h = 0, j = 0, len = 0;
            int ok = unbound_ios_decode_image(bytes, length, &w, &h, &j, &raw, &len);
            try
            {
                if (ok == 0 || raw == null || w <= 0 || h <= 0 || len != (long)w * h * 4)
                    return 0;
                *outBuf = unbound_ios_alloc_buffer(raw, len);
                if (width != null) *width = w;
                if (height != null) *height = h;
                if (isJpeg != null) *isJpeg = j;
                return outBuf->Data != null && outBuf->Length == len ? 1 : 0;
            }
            finally
            {
                if (raw != null) unbound_ios_free_bytes(raw);
            }
        }

        [UnmanagedCallersOnly]
        static void* JobsApiTrampoline() => unbound_ios_jobs_api();

        [UnmanagedCallersOnly]
        static void* WorldApiTrampoline() => unbound_ios_world_api();

        [UnmanagedCallersOnly]
        static int FontGlyphTrampoline(ulong font, uint codepoint, float size, int style, GlyphInfo* outInfo, NativeBuffer* outBuf) =>
            unbound_ios_font_glyph(font, codepoint, size, style, outInfo, outBuf);

        [UnmanagedCallersOnly]
        static uint FontGlyphIndexTrampoline(ulong font, uint codepoint) =>
            unbound_ios_font_glyph_index(font, codepoint);

        [UnmanagedCallersOnly]
        static int FontRenderGlyphTrampoline(ulong font, uint glyph, int pixelSize, int loadFlags, int renderMode, int padding, TextCoreGlyphInfo* outInfo, NativeBuffer* outBuf) =>
            unbound_ios_font_render_glyph(font, glyph, pixelSize, loadFlags, renderMode, padding, outInfo, outBuf);

        static string ReadUtf8(byte* ptr)
        {
            if (ptr == null) return "";
            return Marshal.PtrToStringUTF8((IntPtr)ptr) ?? "";
        }

        internal static void LogDirect(LogType type, string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            var bytes = Encoding.UTF8.GetBytes(message);
            fixed (byte* p = bytes)
                unbound_ios_managed_log((int)type, p, bytes.Length);
        }

        [UnmanagedCallersOnly(EntryPoint = "unbound_ios_managed_boot")]
        public static int Boot(
            byte* dataDirUtf8,
            byte* docsDirUtf8,
            byte* cacheDirUtf8,
            IosDeviceMetrics* metrics)
        {
            try
            {
                PlayerLoopDriver.s_MainThreadId = Thread.CurrentThread.ManagedThreadId;
                SynchronizationContext.SetSynchronizationContext(MainThreadContext.Instance);

                // Initialize the unified NativeApi table (logging, RPC, document loading, image
                // decoding, unified f32 audio, unbound-jobs, and unbound-world SIMD).
                var api = new NativeApi
                {
                    Version = NativeApi.CurrentVersion,
                    Log = &ForwardLog,
                    Call = &CallTrampoline,
                    CallBinary = &CallBinaryTrampoline,
                    TextureDecodeBlocks = &TextureDecodeBlocksTrampoline,
                    DecodeBlockTexel = &DecodeBlockTexelTrampoline,
                    FreeBuffer = &FreeBufferTrampoline,
                    LoadDocuments = &LoadDocumentsTrampoline,
                    ImageDecode = &ImageDecodeTrampoline,
                    ImageEncode = &ImageEncodeTrampoline,
                    FontGlyph = &FontGlyphTrampoline,
                    FontGlyphIndex = &FontGlyphIndexTrampoline,
                    FontRenderGlyph = &FontRenderGlyphTrampoline,
                    JobsApi = &JobsApiTrampoline,
                    WorldApi = &WorldApiTrampoline,
                };
                IosAudioBridge.PopulateApi(ref api);
                IosRenderBridge.PopulateApi(ref api);
                Native.Initialize(&api);
                GraphicsDeviceProfile.Select("Metal", "Direct");

                Handheld.VibrateOverride = () => unbound_ios_vibrate();
                ProjectInfo.IsIosPlayer = true;
                ProjectInfo.ReadOnly = true;
                // Standalone iOS player is not an Editor session; Application.isPlaying is true
                // via ProjectInfo.IsStandalonePlayer while EditorSession.IsPlaying remains false.
                EditorSession.IsPlaying = false;
                Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
                Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);

                s_DataDir = ReadUtf8(dataDirUtf8);
                string docsDir = ReadUtf8(docsDirUtf8);
                string cacheDir = ReadUtf8(cacheDirUtf8);
                long runtimeInitStart = StageProfile.BeginTimestamp();

                string unboundDir = Path.Combine(s_DataDir, "unbound");
                ProjectInfo.UnboundDirectoryPath = cacheDir;
                ProjectInfo.ProjectPath = Directory.Exists(Path.Combine(unboundDir, "ProjectSettings")) ? unboundDir : "";
                ProjectInfo.UnityVersion = Compat.Measured6000_0;
                ProjectInfo.AssetsPath = s_DataDir;
                ProjectInfo.StreamingAssetsPathOverride = Path.Combine(s_DataDir, "Raw");
                ProjectInfo.PersistentDataPath = docsDir;
                ProjectInfo.TemporaryCachePathOverride = cacheDir;

                s_LastTargetFrameRate = int.MinValue;
                Application.TargetFrameRateChanged = SyncTargetFrameRate;
                SyncTargetFrameRate(Application.targetFrameRate);
                if (metrics != null)
                {
                    string sysVer = ReadUtf8(metrics->SystemVersionUtf8);
                    string model = ReadUtf8(metrics->MachineModelUtf8);
                    string vendorId = ReadUtf8(metrics->VendorIdentifierUtf8);
                    Device.ConfigureIos(
                        sysVer,
                        MapDeviceGeneration(model),
                        vendorId,
                        metrics->LowPowerMode != 0,
                        metrics->IosAppOnMac != 0,
                        metrics->RunsOnSimulator != 0);

                    int w = metrics->ScreenWidth > 0 ? metrics->ScreenWidth : 1179;
                    int h = metrics->ScreenHeight > 0 ? metrics->ScreenHeight : 2556;
                    Screen.SetInitialSize(w, h);
                    Rect safeArea = metrics->SafeAreaWidth > 0f && metrics->SafeAreaHeight > 0f
                        ? new Rect(metrics->SafeAreaX, metrics->SafeAreaY, metrics->SafeAreaWidth, metrics->SafeAreaHeight)
                        : new Rect(0f, 0f, w, h);
                    int bootCutoutCount = metrics->Cutouts != null && metrics->CutoutCount > 0
                        ? Math.Min(metrics->CutoutCount, s_CutoutScratch.Length)
                        : 0;
                    for (int i = 0; i < bootCutoutCount; i++)
                    {
                        ref readonly var c = ref metrics->Cutouts[i];
                        s_CutoutScratch[i] = new Rect(c.X, c.Y, c.Width, c.Height);
                    }
                    Screen.SetMobileDisplayMetrics(
                        w,
                        h,
                        metrics->ScreenDpi > 0f ? metrics->ScreenDpi : 326f,
                        safeArea,
                        new ReadOnlySpan<Rect>(s_CutoutScratch, 0, bootCutoutCount),
                        (ScreenOrientation)metrics->ScreenOrientation);
                    CacheDisplayMetrics(w, h, metrics->ScreenDpi > 0f ? metrics->ScreenDpi : 326f, safeArea, metrics->ScreenOrientation, bootCutoutCount);
                    s_LastLowPowerMode = metrics->LowPowerMode != 0 ? 1 : 0;
                }
                s_LastDisplayVersion = unbound_ios_display_version();
                Screen.UpdateDisplayVersion(s_LastDisplayVersion);

                // Populate SystemInfo Metal GPU identity from the attached wgpu adapter before scripts run.
                ConfigureMetalGpuIdentity();

                // Ensure the `UnityEngine` type-forwarding facade is present in AppDomain.GetAssemblies()
                // for plugins that detect Unity iOS via `Assembly("UnityEngine").GetType("UnityEngine.Application")`.
                try { Assembly.Load("UnityEngine"); } catch { }

                IosScriptRegistry.Initialize();
                var scriptMap = new Dictionary<string, (string Assembly, string FullName, int ExecutionOrder)>(StringComparer.OrdinalIgnoreCase);
                var pluginDllMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                LoadManifest(s_DataDir, scriptMap, pluginDllMap);

                IosResourceLoader.Initialize(s_DataDir, scriptMap, pluginDllMap);
                if (IosResourceLoader.Scenes.Count > 0)
                {
                    ProjectInfo.BuildScenes.Clear();
                    for (int i = 0; i < IosResourceLoader.Scenes.Count; i++)
                    {
                        var sc = IosResourceLoader.Scenes[i];
                        ProjectInfo.BuildScenes.Add((sc.Path, sc.Guid));
                    }
                }

                Time.ResetForPlayMode();
                PlayerLoopDriver.EnsureInitializedForStandalone();
                UnityEngine.Rendering.GraphicsSettings.LoadProjectRenderPipelinesFromSettings();
                IosResourceLoader.PreloadPlayerAssets();

                IosScriptRegistry.RunInitializers(RuntimeInitializeLoadType.SubsystemRegistration);
                IosScriptRegistry.RunInitializers(RuntimeInitializeLoadType.AfterAssembliesLoaded);
                IosScriptRegistry.RunInitializers(RuntimeInitializeLoadType.BeforeSplashScreen);
                if (runtimeInitStart != 0L)
                    StageProfile.EmitPhase("runtime_init", StageProfile.ElapsedMsSince(runtimeInitStart));

                long firstSceneStart = StageProfile.BeginTimestamp();
                LoadInitialScene();

                Application.Internal_SetFocusState(true);
                Lifecycle.BroadcastByObject(m => m.OnApplicationPause, false);
                Lifecycle.BroadcastByObject(m => m.OnApplicationFocus, true);

                IosScriptRegistry.RunInitializers(RuntimeInitializeLoadType.AfterSceneLoad);
                if (firstSceneStart != 0L)
                {
                    string sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                    if (string.IsNullOrEmpty(sceneName) && IosResourceLoader.Scenes.Count > 0)
                        sceneName = Path.GetFileNameWithoutExtension(IosResourceLoader.Scenes[0].Path);
                    StageProfile.EmitFirstSceneLoad(sceneName, StageProfile.ElapsedMsSince(firstSceneStart));
                }
                SyncTargetFrameRate(Application.targetFrameRate);
                s_Booted = true;
                LogDirect(LogType.Log, $"Unbound.IosHost: booted (unityVersion={ProjectInfo.UnityVersion}, audio={Native.HasAudio}, world={TransformWorldNative.HasNative}, jobs={Unbound.Runtime.Jobs.JobSystem.HasNative}, isEditor={Application.isEditor}, isPlaying={Application.isPlaying}, editorSession={EditorSession.IsPlaying})");
                return 0;
            }
            catch (Exception e)
            {
                LogDirect(LogType.Exception, $"Unbound iOS managed boot failed: {e}");
                return -1;
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "unbound_ios_managed_tick")]
        public static int Tick(double deltaTime, IosFrameState* frame)
        {
            if (!s_Booted) return 0;
            try
            {
                if (frame != null)
                {
                    int w = frame->ScreenWidth > 0 ? frame->ScreenWidth : Screen.width;
                    int h = frame->ScreenHeight > 0 ? frame->ScreenHeight : Screen.height;
                    float dpi = frame->ScreenDpi > 0f ? frame->ScreenDpi : Screen.dpi;
                    Rect safeArea = frame->SafeAreaWidth > 0f && frame->SafeAreaHeight > 0f
                        ? new Rect(frame->SafeAreaX, frame->SafeAreaY, frame->SafeAreaWidth, frame->SafeAreaHeight)
                        : new Rect(0f, 0f, w, h);
                    int cutoutCount = frame->Cutouts != null && frame->CutoutCount > 0
                        ? Math.Min(frame->CutoutCount, s_CutoutScratch.Length)
                        : 0;
                    bool metricsChanged = w != s_LastScreenWidth
                        || h != s_LastScreenHeight
                        || dpi != s_LastScreenDpi
                        || safeArea != s_LastSafeArea
                        || frame->ScreenOrientation != s_LastOrientation
                        || cutoutCount != s_LastCutoutCount;
                    for (int i = 0; i < cutoutCount; i++)
                    {
                        ref readonly var c = ref frame->Cutouts[i];
                        var rect = new Rect(c.X, c.Y, c.Width, c.Height);
                        s_CutoutScratch[i] = rect;
                        if (!metricsChanged && rect != s_LastCutouts[i])
                            metricsChanged = true;
                    }
                    if (metricsChanged)
                    {
                        Screen.SetMobileDisplayMetrics(
                            w,
                            h,
                            dpi,
                            safeArea,
                            new ReadOnlySpan<Rect>(s_CutoutScratch, 0, cutoutCount),
                            (ScreenOrientation)frame->ScreenOrientation);
                        CacheDisplayMetrics(w, h, dpi, safeArea, frame->ScreenOrientation, cutoutCount);
                    }
                    ulong displayVersion = unbound_ios_display_version();
                    if (displayVersion != s_LastDisplayVersion)
                    {
                        s_LastDisplayVersion = displayVersion;
                        Screen.UpdateDisplayVersion(displayVersion);
                    }
                    int lowPower = frame->LowPowerMode != 0 ? 1 : 0;
                    if (lowPower != s_LastLowPowerMode)
                    {
                        s_LastLowPowerMode = lowPower;
                        Device.UpdateIosLowPowerMode(lowPower != 0);
                    }
                    ApplyTouches(frame->Touches, frame->TouchCount);
                }

                double dt = deltaTime > 0.0 && deltaTime < 1.0 ? deltaTime : (1.0 / 60.0);
                PlayerLoopDriver.StepStandaloneFrame(dt);

                SyncTargetFrameRate(Application.targetFrameRate);

                return PlayerLoopDriver.QuitRequested ? 1 : 0;
            }
            catch (Exception e)
            {
                LogDirect(LogType.Exception, $"Unbound iOS managed tick failed: {e}");
                return 0;
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "unbound_ios_managed_send_message")]
        public static int SendMessage(byte* objUtf8, byte* methodUtf8, byte* msgUtf8)
        {
            if (!s_Booted) return 0;
            try
            {
                string objName = ReadUtf8(objUtf8);
                string methodName = ReadUtf8(methodUtf8);
                string message = ReadUtf8(msgUtf8);
                if (string.IsNullOrEmpty(objName) || string.IsNullOrEmpty(methodName))
                    return 0;

                var go = GameObject.Find(objName);
                if (go == null)
                    return 0;

                go.SendMessage(methodName, message, SendMessageOptions.DontRequireReceiver);
                return 1;
            }
            catch (Exception e)
            {
                LogDirect(LogType.Exception, $"Unbound iOS UnitySendMessage dispatch failed: {e}");
                return 0;
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "unbound_ios_managed_lifecycle")]
        public static void OnLifecycle(int kind, byte* payloadUtf8)
        {
            if (!s_Booted) return;
            try
            {
                switch (kind)
                {
                    case LifecycleDidBecomeActive:
                        Application.Internal_FocusChanged(true);
                        Lifecycle.BroadcastByObject(m => m.OnApplicationPause, false);
                        Lifecycle.BroadcastByObject(m => m.OnApplicationFocus, true);
                        break;
                    case LifecycleWillResignActive:
                        Application.Internal_FocusChanged(false);
                        Lifecycle.BroadcastByObject(m => m.OnApplicationFocus, false);
                        break;
                    case LifecycleDidEnterBackground:
                        Lifecycle.BroadcastByObject(m => m.OnApplicationPause, true);
                        break;
                    case LifecycleWillEnterForeground:
                        Lifecycle.BroadcastByObject(m => m.OnApplicationPause, false);
                        break;
                    case LifecycleOpenUrl:
                    case LifecycleContinueUserActivity:
                        Application.Internal_DeepLink(ReadUtf8(payloadUtf8));
                        break;
                    case LifecycleMemoryWarning:
                        Application.Internal_LowMemory();
                        break;
                    case LifecycleWillTerminate:
                        ShutdownCore();
                        break;
                }
            }
            catch (Exception e)
            {
                LogDirect(LogType.Exception, $"Unbound iOS lifecycle event {kind} failed: {e}");
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "unbound_ios_managed_shutdown")]
        public static void Shutdown() => ShutdownCore();

        static void SyncTargetFrameRate(int targetFps)
        {
            if (targetFps != s_LastTargetFrameRate)
            {
                s_LastTargetFrameRate = targetFps;
                unbound_ios_set_target_frame_rate(targetFps);
            }
        }

        static void ShutdownCore()
        {
            if (!s_Booted) return;
            s_Booted = false;
            Application.TargetFrameRateChanged = null;
            try
            {
                Lifecycle.BroadcastByObject(m => m.OnApplicationQuit, null);
                Application.Internal_Quitting();
            }
            catch (Exception e)
            {
                LogDirect(LogType.Exception, $"Unbound iOS managed shutdown failed: {e}");
            }
        }

        static void CacheDisplayMetrics(int width, int height, float dpi, Rect safeArea, int orientation, int cutoutCount)
        {
            s_LastScreenWidth = width;
            s_LastScreenHeight = height;
            s_LastScreenDpi = dpi;
            s_LastSafeArea = safeArea;
            s_LastOrientation = orientation;
            s_LastCutoutCount = cutoutCount;
            for (int i = 0; i < cutoutCount; i++)
                s_LastCutouts[i] = s_CutoutScratch[i];
        }

        static void ApplyTouches(IosTouchPoint* nativeTouches, int count)
        {
            if (nativeTouches == null || count <= 0)
            {
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                return;
            }
            int clamped = count > s_TouchScratch.Length ? s_TouchScratch.Length : count;
            for (int i = 0; i < clamped; i++)
            {
                ref readonly var src = ref nativeTouches[i];
                var t = new Touch
                {
                    fingerId = src.FingerId,
                    position = new Vector2(src.PosX, src.PosY),
                    rawPosition = new Vector2(src.RawPosX, src.RawPosY),
                    deltaPosition = new Vector2(src.DeltaX, src.DeltaY),
                    deltaTime = src.DeltaTime,
                    tapCount = src.TapCount,
                    phase = (TouchPhase)src.Phase,
                    pressure = src.Pressure,
                    maximumPossiblePressure = src.MaxPressure,
                    radius = src.Radius,
                    radiusVariance = src.RadiusVariance,
                    type = (TouchType)src.TouchType,
                };
                s_TouchScratch[i] = t;
            }
            Input.SetIosTouches(new ReadOnlySpan<Touch>(s_TouchScratch, 0, clamped));
        }

        static void LoadManifest(
            string dataDir,
            Dictionary<string, (string Assembly, string FullName, int ExecutionOrder)> scriptMap,
            Dictionary<string, string> pluginDllMap)
        {
            string manifestPath = Path.Combine(dataDir, "unbound", "manifest.json");
            if (!File.Exists(manifestPath))
                manifestPath = Path.Combine(dataDir, "manifest.json");
            if (!File.Exists(manifestPath))
                return;

            string json = File.ReadAllText(manifestPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("product_name", out var prod) && prod.ValueKind == JsonValueKind.String)
                ProjectInfo.ProductName = prod.GetString() ?? "";
            if (root.TryGetProperty("bundle_identifier", out var bid) && bid.ValueKind == JsonValueKind.String)
                ProjectInfo.Identifier = bid.GetString() ?? "";
            if (root.TryGetProperty("version_name", out var ver) && ver.ValueKind == JsonValueKind.String)
                ProjectInfo.BundleVersion = ver.GetString() ?? "1.0";
            if (root.TryGetProperty("unity_version", out var uver) && uver.ValueKind == JsonValueKind.String)
            {
                string uv = uver.GetString() ?? "";
                if (!string.IsNullOrEmpty(uv))
                    ProjectInfo.UnityVersion = uv;
            }

            if (root.TryGetProperty("script_map", out var sm) && sm.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in sm.EnumerateObject())
                {
                    string guid = prop.Name;
                    var val = prop.Value;
                    string asm = val.TryGetProperty("assembly", out var a) ? a.GetString() ?? "" : "";
                    string ns = val.TryGetProperty("namespace", out var n) ? n.GetString() ?? "" : "";
                    string cls = val.TryGetProperty("class_name", out var c) ? c.GetString() ?? "" : "";
                    int order = val.TryGetProperty("execution_order", out var o) && o.TryGetInt32(out var ov) ? ov : 0;
                    string fullName = string.IsNullOrEmpty(ns) ? cls : $"{ns}.{cls}";
                    scriptMap[guid] = (asm, fullName, order);
                }
            }

            if (root.TryGetProperty("plugin_dll_guids", out var pdg) && pdg.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in pdg.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string asmName = prop.Value.GetString() ?? "";
                        if (!string.IsNullOrEmpty(asmName))
                            pluginDllMap[prop.Name] = asmName;
                    }
                }
            }

            if (root.TryGetProperty("assembly_references", out var asmRefs) && asmRefs.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in asmRefs.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                    var list = new List<string>();
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string rf = item.GetString();
                            if (!string.IsNullOrEmpty(rf)) list.Add(rf);
                        }
                    }
                    Unbound.MonoTypeNames.RegisterReferencedAssemblies(prop.Name, list.ToArray());
                }
            }

            ProjectInfo.BuildScenes.Clear();
            if (root.TryGetProperty("root_assemblies", out var rootAsms) && rootAsms.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rootAsms.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    string asmName = item.GetString();
                    if (string.IsNullOrEmpty(asmName)) continue;
                    DiscoverRuntimeInitializers(asmName);
                }
            }
        }

        static void DiscoverRuntimeInitializers(string assemblyName)
        {
            try
            {
                var asm = Assembly.Load(assemblyName);
                GameDomain.RegisterStandaloneAssembly(asm);
                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                foreach (var type in asm.GetTypes())
                {
                    foreach (var method in type.GetMethods(flags))
                    {
                        if (method.IsGenericMethodDefinition || method.GetParameters().Length != 0)
                            continue;
                        var attrs = method.GetCustomAttributes<RuntimeInitializeOnLoadMethodAttribute>(inherit: true);
                        foreach (var attr in attrs)
                        {
                            var captured = method;
                            IosScriptRegistry.RegisterInitializer(attr.loadType, () => captured.Invoke(null, null));
                        }
                    }
                }
            }
            catch
            {
                // Ignore assemblies that are not present or have no runtime initializers.
            }
        }

        static void ConfigureMetalGpuIdentity()
        {
            try
            {
                string json = Native.Call("gpu-info", "{}");
                if (string.IsNullOrEmpty(json)) return;
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("available", out var avail) || !avail.GetBoolean())
                    return;
                string name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
                string vendor = root.TryGetProperty("vendor", out var v) ? v.GetString() : "Apple";
                string version = root.TryGetProperty("version", out var ver) ? ver.GetString() : "Metal";
                int vendorId = root.TryGetProperty("vendorId", out var vid) ? (int)vid.GetUInt32() : 0;
                int deviceId = root.TryGetProperty("deviceId", out var did) ? (int)did.GetUInt32() : 0;
                int memoryMb = root.TryGetProperty("memoryMb", out var mem)
                    ? (int)Math.Min(mem.GetUInt64(), (ulong)int.MaxValue)
                    : 2048;
                MachineIdentity.SetIosGpu(name, vendor, version, vendorId, deviceId, memoryMb);
            }
            catch
            {
            }
        }

        static void LoadInitialScene()
        {
            if (IosResourceLoader.Scenes.Count == 0)
                throw new InvalidOperationException("Unbound iOS: no packed .udoc build scene found in Data/unbound/resources.json.");

            var first = IosResourceLoader.Scenes[0];
            // Run BeforeSceneLoad after UnloadForSingleLoad has made the initial scene active
            // and loaded its inactive roots (matching Unity 6000.0 and PlayerLoopDriver), so
            // non-DontDestroyOnLoad GameObjects created during BeforeSceneLoad belong to the
            // initial scene instead of being destroyed when it loads.
            UnityEngine.SceneManagement.SceneManagerInternal.LoadPath(
                first.Path,
                playModeEntry: true,
                playModeInitializers: false,
                beforeSceneLoad: () => IosScriptRegistry.RunInitializers(RuntimeInitializeLoadType.BeforeSceneLoad));
        }

        static DeviceGeneration MapDeviceGeneration(string model)
        {
            if (string.IsNullOrEmpty(model)) return DeviceGeneration.Unknown;
            return model switch
            {
                "iPhone14,7" => DeviceGeneration.iPhone14,
                "iPhone14,8" => DeviceGeneration.iPhone14Plus,
                "iPhone15,2" => DeviceGeneration.iPhone14Pro,
                "iPhone15,3" => DeviceGeneration.iPhone14ProMax,
                "iPhone15,4" => DeviceGeneration.iPhone15,
                "iPhone15,5" => DeviceGeneration.iPhone15Plus,
                "iPhone16,1" => DeviceGeneration.iPhone15Pro,
                "iPhone16,2" => DeviceGeneration.iPhone15ProMax,
                "iPhone17,3" => DeviceGeneration.iPhone16,
                "iPhone17,4" => DeviceGeneration.iPhone16Plus,
                "iPhone17,1" => DeviceGeneration.iPhone16Pro,
                "iPhone17,2" => DeviceGeneration.iPhone16ProMax,
                "iPhone17,5" => DeviceGeneration.iPhone16e,
                _ when model.StartsWith("iPhone", StringComparison.Ordinal) => DeviceGeneration.iPhoneUnknown,
                _ when model.StartsWith("iPad", StringComparison.Ordinal) => DeviceGeneration.iPadUnknown,
                _ when model.StartsWith("iPod", StringComparison.Ordinal) => DeviceGeneration.iPodTouchUnknown,
                _ => DeviceGeneration.Unknown,
            };
        }
    }
}
