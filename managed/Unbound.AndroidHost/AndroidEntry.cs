using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unbound.MobileHost;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.AndroidHost;

internal sealed class AndroidBootConfig
{
    public string DataDir { get; set; } = "";
    public string ManagedDir { get; set; } = "";
    public string FacadeDir { get; set; } = "";
    public string ProductName { get; set; } = "UnboundPlayer";
    public string CompanyName { get; set; } = "DefaultCompany";
    public string PackageName { get; set; } = "com.unbound.player";
    public string VersionName { get; set; } = "1.0";
    public string UnityVersion { get; set; } = "6000.0.71f1";
    public string GraphicsDevice { get; set; } = "Vulkan";
    public string GraphicsDeviceName { get; set; } = "";
    public string GraphicsDeviceVendor { get; set; } = "";
    public string GraphicsDeviceVersion { get; set; } = "";
    public int GraphicsDeviceVendorId { get; set; }
    public int GraphicsDeviceId { get; set; }
    public string OperatingSystem { get; set; } = "";
    public string DeviceModel { get; set; } = "";
    public string FirstScene { get; set; } = "";
    public int ScreenWidth { get; set; } = 1080;
    public int ScreenHeight { get; set; } = 1920;
    public List<AndroidSceneEntry> BuildScenes { get; set; } = new();
    public List<AndroidAssemblyEntry> Assemblies { get; set; } = new();
    public List<AndroidPreloadedAssetEntry> PreloadedAssets { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public List<string> Layers { get; set; } = new();
    public List<AndroidSortingLayerEntry> SortingLayers { get; set; } = new();
    public float FixedDeltaTime { get; set; } = 0.02f;
    public float MaximumDeltaTime { get; set; } = 0.33333334f;
    public float TimeScale { get; set; } = 1f;
    public int ColorSpace { get; set; }
    public int TransparencySortMode { get; set; }
    public float[] TransparencySortAxis { get; set; } = new[] { 0f, 0f, 1f };
    public Dictionary<string, Dictionary<string, AndroidBuiltinEntry>> Builtins { get; set; } = new();
}

internal sealed class AndroidBuiltinEntry
{
    public int Class { get; set; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

internal sealed class AndroidSortingLayerEntry
{
    public string Name { get; set; } = "";
    public int Id { get; set; }
    public bool Locked { get; set; }
}

internal sealed class AndroidPreloadedAssetEntry
{
    public string Guid { get; set; } = "";
    public long FileId { get; set; }
}

internal sealed class AndroidSceneEntry
{
    public string Path { get; set; } = "";
    public string PackPath { get; set; } = "";
}

internal sealed class AndroidAssemblyEntry
{
    public string Name { get; set; } = "";
    public string Dll { get; set; } = "";
    public string? PluginGuid { get; set; }
    public List<AndroidScriptEntry> Scripts { get; set; } = new();
}

internal sealed class AndroidScriptEntry
{
    public string FileName { get; set; } = "";
    public string? ClassName { get; set; }
    public string Guid { get; set; } = "";
    public string? Namespace { get; set; }
}

[StructLayout(LayoutKind.Sequential)]
internal struct AndroidTouchEvent
{
    public int FingerId;
    public int Phase;
    public float X;
    public float Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AndroidKeyEvent
{
    public int KeyCode;
    public int Pressed;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AndroidCutoutRect
{
    public float X;
    public float Y;
    public float Width;
    public float Height;
}

/// <summary>Matches <c>AndroidDisplayMetrics</c> in <c>crates/unbound-android/src/managed_host.rs</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AndroidDisplayMetrics
{
    public ulong Version;
    public float Dpi;
    public float SafeX;
    public float SafeY;
    public float SafeWidth;
    public float SafeHeight;
    public int Orientation;
    public int CutoutCount;
    public AndroidCutoutRect Cutout0;
    public AndroidCutoutRect Cutout1;
    public AndroidCutoutRect Cutout2;
    public AndroidCutoutRect Cutout3;
    public AndroidCutoutRect Cutout4;
    public AndroidCutoutRect Cutout5;
    public AndroidCutoutRect Cutout6;
    public AndroidCutoutRect Cutout7;
}

/// <summary>
/// Native entry points invoked by <c>libunbound.so</c> via <c>coreclr_create_delegate</c>.
/// Boots Unbound's managed <c>UnityEngine</c> runtime on Android, enables the live JNI bridge,
/// real-time AAudio backend, texture/image/font importers, touch forwarding, and delegates
/// multi-pass rendering to shared <see cref="MobileFramePipeline"/> backed by
/// <c>unbound-mobile-runtime</c>.
/// </summary>
public static unsafe class AndroidEntry
{
    const string Lib = "unbound";
    const ulong SkyboxCubeMeshId = 0xFFFF_FFFF_0000_0001UL;
    const ulong SkyboxFaceMeshBaseId = 0xFFFF_FFFF_0000_0010UL;
    static bool s_SkyboxMeshesUploaded;

    static readonly Dictionary<ulong, (int PosVer, int IdxVer, int SyncVer)> s_UploadedMeshes = new();
    static readonly byte[] s_KeyBitmap = new byte[64];
    static readonly AndroidKeyEvent[] s_RawKeyScratch = new AndroidKeyEvent[32];
    static readonly KeyEvent[] s_FrameKeyEventScratch = new KeyEvent[32];
    static bool s_HasFocus = true;
    static bool s_IsPaused;
    static readonly MobileTouchTracker s_TouchTracker = new();
    static readonly Touch[] s_TouchOutScratch = new Touch[MobileTouchTracker.MaxTouches];
    static readonly AndroidTouchEvent[] s_RawTouchScratch = new AndroidTouchEvent[32];
    static float s_LastPointerX;
    static float s_LastPointerY;
    static bool s_HasPointerPos;
    static ulong s_LastDisplayMetricsVersion = ulong.MaxValue;
    static int s_LastDisplayMetricsWidth;
    static int s_LastDisplayMetricsHeight;
    static bool s_Initialized;
    static readonly AndroidRenderBackend s_RenderBackend = new();

    // ---- Native callbacks exported by libunbound.so ----

    [DllImport(Lib, EntryPoint = "unbound_android_register_host_callbacks", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeRegisterHostCallbacks(
        delegate* unmanaged<IntPtr, int, int> initFn,
        delegate* unmanaged<float, int, int, int> tickFn,
        delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> deliverFn,
        delegate* unmanaged<void> shutdownFn);

    [DllImport(Lib, EntryPoint = "unbound_android_log", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeLog(int level, byte* text, int length);

    [DllImport(Lib, EntryPoint = "unbound_android_free_buffer", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeFreeBuffer(NativeBuffer buffer);

    [DllImport(Lib, EntryPoint = "unbound_android_call", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeCall(byte* method, int methodLen, byte* req, int reqLen, NativeBuffer* outBuf);

    [DllImport(Lib, EntryPoint = "unbound_android_load_documents", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeLoadDocuments(byte* path, int length, NativeBuffer* outBuf);

    [DllImport(Lib, EntryPoint = "unbound_android_import_texture", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeImportTexture(ulong handle, byte* guid, int guidLen, ImportedTextureInfo* outInfo);

    [DllImport(Lib, EntryPoint = "unbound_android_upload_texture", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeUploadTexture(ulong handle, TexturePacket* packet);

    [DllImport(Lib, EntryPoint = "unbound_android_release_texture", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeReleaseTexture(ulong handle);

    [DllImport(Lib, EntryPoint = "unbound_android_image_decode", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeImageDecode(byte* bytes, int length, int* width, int* height, int* isJpeg, NativeBuffer* outBuf);

    [DllImport(Lib, EntryPoint = "unbound_android_font_glyph", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeFontGlyph(ulong font, uint codepoint, float size, int style, GlyphInfo* outInfo, NativeBuffer* outBuf);

    [DllImport(Lib, EntryPoint = "unbound_android_font_glyph_index", CallingConvention = CallingConvention.Cdecl)]
    static extern uint NativeFontGlyphIndex(ulong font, uint codepoint);

    [DllImport(Lib, EntryPoint = "unbound_android_font_render_glyph", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeFontRenderGlyph(ulong font, uint glyph, int pixelSize, int loadFlags, int renderMode, int padding, TextCoreGlyphInfo* outInfo, NativeBuffer* outBuf);

    // ---- Audio native callbacks exported by libunbound.so ----

    [DllImport(Lib, EntryPoint = "unbound_android_audio_import_clip", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeAudioImportClip(ulong handle, byte* guid, int guidLen, AudioClipInfo* outInfo);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_decode_clip", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeAudioDecodeClip(ulong handle, byte* data, int len, int audioType, int headerOnly, AudioClipInfo* outInfo);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_create_clip", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeAudioCreateClip(ulong handle, int frames, int channels, int frequency, int stream);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_clip_data", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeAudioClipData(ulong handle, int offsetFrames, float* data, int len, int write);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_release_clip", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeAudioReleaseClip(ulong handle);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_update_source", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeAudioUpdateSource(ulong handle, AudioSourcePacket* packet);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_source_command", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeAudioSourceCommand(ulong handle, AudioSourceCommand* cmd);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_source_state", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeAudioSourceState(ulong handle, AudioSourceState* outState);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_release_source", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeAudioReleaseSource(ulong handle);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_update_group", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeAudioUpdateGroup(ulong handle, float gain, float pitch);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_frame", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeAudioFrame(AudioFramePacket* packet, AudioStatus* outStatus);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_dsp_time", CallingConvention = CallingConvention.Cdecl)]
    static extern double NativeAudioDspTime();

    [DllImport(Lib, EntryPoint = "unbound_android_audio_advance", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeAudioAdvance(double realDelta);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_output_data", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeAudioOutputData(ulong handle, int channel, float* data, int len, int window);

    [DllImport(Lib, EntryPoint = "unbound_android_audio_set_callback", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeAudioSetCallback(delegate* unmanaged<int, ulong, float*, int, int, long, void> cb);

    // ---- Plugins, Jobs, World, Touch & Render native callbacks ----

    [DllImport(Lib, EntryPoint = "unbound_android_plugin_load", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativePluginLoad(void* loadFn);

    [DllImport(Lib, EntryPoint = "unbound_android_resolve_native_library", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr NativeResolveNativeLibrary(byte* name, int length);

    [DllImport(Lib, EntryPoint = "unbound_android_jobs_api", CallingConvention = CallingConvention.Cdecl)]
    static extern void* NativeJobsApi();

    [DllImport(Lib, EntryPoint = "unbound_android_world_api", CallingConvention = CallingConvention.Cdecl)]
    static extern void* NativeWorldApi();

    [DllImport(Lib, EntryPoint = "unbound_android_poll_touches", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativePollTouches(AndroidTouchEvent* outEvents, int maxCount);

    [DllImport(Lib, EntryPoint = "unbound_android_poll_key_events", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativePollKeyEvents(AndroidKeyEvent* outEvents, int maxCount);

    [DllImport(Lib, EntryPoint = "unbound_android_set_back_button_leaves_app", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeSetBackButtonLeavesApp(int leaves);

    [DllImport(Lib, EntryPoint = "unbound_android_vibrate", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeVibrate();

    [DllImport(Lib, EntryPoint = "unbound_android_register_lifecycle_callback", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeRegisterLifecycleCallback(delegate* unmanaged<int, int, IntPtr, void> cb);

    [DllImport(Lib, EntryPoint = "unbound_android_get_display_metrics", CallingConvention = CallingConvention.Cdecl)]
    static extern int NativeGetDisplayMetrics(int screenWidth, int screenHeight, AndroidDisplayMetrics* outMetrics);

    [DllImport(Lib, EntryPoint = "unbound_android_set_target_frame_rate", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeSetTargetFrameRate(int fps);

    [DllImport(Lib, EntryPoint = "unbound_android_begin_frame", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeBeginFrame();

    [DllImport(Lib, EntryPoint = "unbound_android_begin_pass", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeBeginPass(int isOverlay, uint clearFlags, float r, float g, float b, float a, float* viewProj16);

    [DllImport(Lib, EntryPoint = "unbound_android_begin_pass_target", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeBeginPassTarget(
        ulong targetTextureId,
        uint targetWidth,
        uint targetHeight,
        int isOverlay,
        uint clearFlags,
        float r,
        float g,
        float b,
        float a,
        float* viewProj16);

    [DllImport(Lib, EntryPoint = "unbound_android_sort_draw_keys", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeSortDrawKeys(
        MobileDrawSortKey* keys,
        int count,
        uint* outOpaque,
        int* outOpaqueCount,
        uint* outTransparent,
        int* outTransparentCount);

    [DllImport(Lib, EntryPoint = "unbound_android_build_and_set_pass_lighting", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeBuildAndSetPassLighting(
        MobileSceneLightingInput* input,
        MobileRawSceneLight* lights,
        int lightCount);

    [DllImport(Lib, EntryPoint = "unbound_android_ensure_skybox_meshes", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeEnsureSkyboxMeshes(ulong fullCubeId, ulong faceMeshBaseId);

    [DllImport(Lib, EntryPoint = "unbound_android_submit_draw", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeSubmitDraw(
        ulong meshId,
        ulong textureId,
        uint mode,
        ulong stateFlags,
        float* vertices,
        uint vertexCount,
        uint* indices,
        uint indexCount,
        float* model16,
        float* color4,
        float* outlineColor4,
        float* sdfParams4,
        float* clipRect4);

    [DllImport(Lib, EntryPoint = "unbound_android_submit_draw_pbr", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeSubmitDrawPbr(
        ulong meshId,
        ulong textureId,
        ulong bumpTextureId,
        uint mode,
        ulong stateFlags,
        float* vertices,
        uint vertexCount,
        uint* indices,
        uint indexCount,
        float* model16,
        float* color4,
        float* emissionColor4,
        float* pbrParams4,
        float* pbrExtra4,
        float* clipRect4);

    // ---- UnmanagedCallersOnly trampolines for NativeApi ----

    [UnmanagedCallersOnly]
    static void LogTrampoline(int level, byte* text, int length) => NativeLog(level, text, length);

    [UnmanagedCallersOnly]
    static void FreeBufferTrampoline(NativeBuffer buf) => NativeFreeBuffer(buf);

    [UnmanagedCallersOnly]
    static int CallTrampoline(byte* method, int methodLen, byte* req, int reqLen, NativeBuffer* outBuf) =>
        NativeCall(method, methodLen, req, reqLen, outBuf);

    [UnmanagedCallersOnly]
    static int LoadDocumentsTrampoline(byte* path, int length, NativeBuffer* outBuf) =>
        NativeLoadDocuments(path, length, outBuf);

    [UnmanagedCallersOnly]
    static void SubmitCommandsTrampoline(byte* data, long length) { }

    [UnmanagedCallersOnly]
    static int ImportTextureTrampoline(ulong handle, byte* guid, int guidLen, ImportedTextureInfo* outInfo) =>
        NativeImportTexture(handle, guid, guidLen, outInfo);

    [UnmanagedCallersOnly]
    static void UploadTextureTrampoline(ulong handle, TexturePacket* packet) =>
        NativeUploadTexture(handle, packet);

    [UnmanagedCallersOnly]
    static void ReleaseTextureTrampoline(ulong handle) =>
        NativeReleaseTexture(handle);

    [UnmanagedCallersOnly]
    static int ImageDecodeTrampoline(byte* bytes, int length, int* width, int* height, int* isJpeg, NativeBuffer* outBuf) =>
        NativeImageDecode(bytes, length, width, height, isJpeg, outBuf);

    [UnmanagedCallersOnly]
    static int FontGlyphTrampoline(ulong font, uint codepoint, float size, int style, GlyphInfo* outInfo, NativeBuffer* outBuf) =>
        NativeFontGlyph(font, codepoint, size, style, outInfo, outBuf);

    [UnmanagedCallersOnly]
    static uint FontGlyphIndexTrampoline(ulong font, uint codepoint) =>
        NativeFontGlyphIndex(font, codepoint);

    [UnmanagedCallersOnly]
    static int FontRenderGlyphTrampoline(ulong font, uint glyph, int pixelSize, int loadFlags, int renderMode, int padding, TextCoreGlyphInfo* outInfo, NativeBuffer* outBuf) =>
        NativeFontRenderGlyph(font, glyph, pixelSize, loadFlags, renderMode, padding, outInfo, outBuf);

    [UnmanagedCallersOnly]
    static int AudioImportClipTrampoline(ulong handle, byte* guid, int guidLen, AudioClipInfo* outInfo) =>
        NativeAudioImportClip(handle, guid, guidLen, outInfo);

    [UnmanagedCallersOnly]
    static int AudioDecodeClipTrampoline(ulong handle, byte* data, int len, int audioType, int headerOnly, AudioClipInfo* outInfo) =>
        NativeAudioDecodeClip(handle, data, len, audioType, headerOnly, outInfo);

    [UnmanagedCallersOnly]
    static void AudioCreateClipTrampoline(ulong handle, int frames, int channels, int frequency, int stream) =>
        NativeAudioCreateClip(handle, frames, channels, frequency, stream);

    [UnmanagedCallersOnly]
    static int AudioClipDataTrampoline(ulong handle, int offsetFrames, float* data, int len, int write) =>
        NativeAudioClipData(handle, offsetFrames, data, len, write);

    [UnmanagedCallersOnly]
    static void AudioReleaseClipTrampoline(ulong handle) =>
        NativeAudioReleaseClip(handle);

    [UnmanagedCallersOnly]
    static int AudioUpdateSourceTrampoline(ulong handle, AudioSourcePacket* packet) =>
        NativeAudioUpdateSource(handle, packet);

    [UnmanagedCallersOnly]
    static int AudioSourceCommandTrampoline(ulong handle, AudioSourceCommand* cmd) =>
        NativeAudioSourceCommand(handle, cmd);

    [UnmanagedCallersOnly]
    static void AudioSourceStateTrampoline(ulong handle, AudioSourceState* outState) =>
        NativeAudioSourceState(handle, outState);

    [UnmanagedCallersOnly]
    static void AudioReleaseSourceTrampoline(ulong handle) =>
        NativeAudioReleaseSource(handle);

    [UnmanagedCallersOnly]
    static void AudioUpdateGroupTrampoline(ulong handle, float gain, float pitch) =>
        NativeAudioUpdateGroup(handle, gain, pitch);

    [UnmanagedCallersOnly]
    static void AudioFrameTrampoline(AudioFramePacket* packet, AudioStatus* outStatus) =>
        NativeAudioFrame(packet, outStatus);

    [UnmanagedCallersOnly]
    static double AudioDspTimeTrampoline() =>
        NativeAudioDspTime();

    [UnmanagedCallersOnly]
    static void AudioAdvanceTrampoline(double realDelta) =>
        NativeAudioAdvance(realDelta);

    [UnmanagedCallersOnly]
    static int AudioOutputDataTrampoline(ulong handle, int channel, float* data, int len, int window) =>
        NativeAudioOutputData(handle, channel, data, len, window);

    [UnmanagedCallersOnly]
    static void AudioSetCallbackTrampoline(delegate* unmanaged<int, ulong, float*, int, int, long, void> cb) =>
        NativeAudioSetCallback(cb);

    [UnmanagedCallersOnly]
    static void PluginLoadTrampoline(void* loadFn) => NativePluginLoad(loadFn);

    [UnmanagedCallersOnly]
    static void* JobsApiTrampoline() => NativeJobsApi();

    [UnmanagedCallersOnly]
    static void* WorldApiTrampoline() => NativeWorldApi();

    static void LogInfo(string msg)
    {
        var bytes = Encoding.UTF8.GetBytes(msg);
        fixed (byte* p = bytes) NativeLog((int)LogType.Log, p, bytes.Length);
    }

    static void LogError(string msg)
    {
        var bytes = Encoding.UTF8.GetBytes(msg);
        fixed (byte* p = bytes) NativeLog((int)LogType.Error, p, bytes.Length);
    }

    [UnmanagedCallersOnly]
    public static int RegisterCallbacks()
    {
        NativeRegisterHostCallbacks(&Initialize, &Tick, &DeliverMessage, &Shutdown);
        return 0;
    }

    [System.Diagnostics.CodeAnalysis.DynamicDependency(nameof(RegisterCallbacks), typeof(AndroidEntry))]
    public static int Main(string[] args)
    {
        NativeRegisterHostCallbacks(&Initialize, &Tick, &DeliverMessage, &Shutdown);
        return 0;
    }

    [UnmanagedCallersOnly]
    public static int Initialize(IntPtr configJsonPtr, int configJsonLen)
    {
        try
        {
            if (s_Initialized) return 0;

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                LogError($"Unbound.AndroidHost: UnhandledException (terminating={args.IsTerminating}): {args.ExceptionObject}");
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                LogError($"Unbound.AndroidHost: UnobservedTaskException: {args.Exception}");
                args.SetObserved();
            };

            var api = new NativeApi
            {
                Version = NativeApi.CurrentVersion,
                Log = &LogTrampoline,
                Call = &CallTrampoline,
                FreeBuffer = &FreeBufferTrampoline,
                LoadDocuments = &LoadDocumentsTrampoline,
                SubmitCommands = &SubmitCommandsTrampoline,
                UploadTexture = &UploadTextureTrampoline,
                ImportTexture = &ImportTextureTrampoline,
                ReleaseTexture = &ReleaseTextureTrampoline,
                ImageDecode = &ImageDecodeTrampoline,
                FontGlyph = &FontGlyphTrampoline,
                FontGlyphIndex = &FontGlyphIndexTrampoline,
                FontRenderGlyph = &FontRenderGlyphTrampoline,
                AudioImportClip = &AudioImportClipTrampoline,
                AudioDecodeClip = &AudioDecodeClipTrampoline,
                AudioCreateClip = &AudioCreateClipTrampoline,
                AudioClipData = &AudioClipDataTrampoline,
                AudioReleaseClip = &AudioReleaseClipTrampoline,
                AudioUpdateSource = &AudioUpdateSourceTrampoline,
                AudioSourceCommand = &AudioSourceCommandTrampoline,
                AudioSourceState = &AudioSourceStateTrampoline,
                AudioReleaseSource = &AudioReleaseSourceTrampoline,
                AudioUpdateGroup = &AudioUpdateGroupTrampoline,
                AudioFrame = &AudioFrameTrampoline,
                AudioDspTime = &AudioDspTimeTrampoline,
                AudioAdvance = &AudioAdvanceTrampoline,
                AudioOutputData = &AudioOutputDataTrampoline,
                AudioSetCallback = &AudioSetCallbackTrampoline,
                PluginLoad = &PluginLoadTrampoline,
                JobsApi = &JobsApiTrampoline,
                WorldApi = &WorldApiTrampoline,
            };
            Native.Initialize(&api);

            string json = configJsonPtr != IntPtr.Zero && configJsonLen > 0
                ? Encoding.UTF8.GetString((byte*)configJsonPtr, configJsonLen)
                : "{}";
            var cfg = ParseBootConfig(json);

            ProjectInfo.IsAndroidPlayer = true;
            ProjectInfo.UnityVersion = string.IsNullOrEmpty(cfg.UnityVersion) ? Compat.Measured6000_0 : cfg.UnityVersion;
            ProjectInfo.ProductName = cfg.ProductName;
            ProjectInfo.CompanyName = cfg.CompanyName;
            ProjectInfo.Identifier = cfg.PackageName;
            ProjectInfo.BundleVersion = cfg.VersionName;
            ProjectInfo.ProjectPath = cfg.DataDir;
            ProjectInfo.ProjectRootPath = cfg.DataDir;
            ProjectInfo.UnboundDirectoryPath = cfg.DataDir;
            ProjectInfo.AssetsPath = Path.Combine(cfg.DataDir, "assets", "Assets");
            ProjectInfo.PersistentDataPath = Path.Combine(cfg.DataDir, "persistent");
            ProjectInfo.ReadOnly = true;
            Directory.CreateDirectory(ProjectInfo.PersistentDataPath);
            if (Directory.Exists(cfg.DataDir)) Directory.SetCurrentDirectory(cfg.DataDir);

            if (!string.IsNullOrEmpty(cfg.GraphicsDeviceName))
            {
                MachineIdentity.SetAndroidGpu(
                    cfg.GraphicsDeviceName,
                    cfg.GraphicsDeviceVendor,
                    cfg.GraphicsDeviceVersion,
                    cfg.GraphicsDeviceVendorId,
                    cfg.GraphicsDeviceId);
            }
            MachineIdentity.SetAndroidOs(cfg.OperatingSystem, cfg.DeviceModel);

            GraphicsDeviceProfile.Select(
                string.IsNullOrEmpty(cfg.GraphicsDevice) ? "Vulkan" : cfg.GraphicsDevice,
                "Direct");

            AndroidBridge.EnsureInitialized();
            Handheld.VibrateOverride = () => NativeVibrate();
            NativeRegisterLifecycleCallback(&OnLifecycle);

            // Apply packed ProjectSettings (tags, layers, sorting layers, time, color space, sort mode).
            if (cfg.Tags.Count > 0) TagManager.SetProjectTags(cfg.Tags);
            if (cfg.Layers.Count > 0) TagManager.SetProjectLayers(cfg.Layers);
            if (cfg.SortingLayers.Count > 0)
            {
                SortingLayer.s_Layers.Clear();
                for (int i = 0; i < cfg.SortingLayers.Count; i++)
                {
                    var sl = cfg.SortingLayers[i];
                    SortingLayer.AddProjectLayer(sl.Name, sl.Id, sl.Locked);
                }
            }
            Time.SetFixedDeltaTime(cfg.FixedDeltaTime > 0f ? cfg.FixedDeltaTime : 0.02f);
            Time.s_MaximumDeltaTime = cfg.MaximumDeltaTime > 0f ? cfg.MaximumDeltaTime : 0.33333334f;
            Time.s_TimeScale = cfg.TimeScale >= 0f ? cfg.TimeScale : 1f;
            QualitySettings.s_ColorSpace = cfg.ColorSpace == 1 ? ColorSpace.Linear : ColorSpace.Gamma;
            GraphicsSettings.transparencySortMode = (TransparencySortMode)cfg.TransparencySortMode;
            if (cfg.TransparencySortAxis.Length == 3)
                GraphicsSettings.transparencySortAxis = new Vector3(cfg.TransparencySortAxis[0], cfg.TransparencySortAxis[1], cfg.TransparencySortAxis[2]);

            int initW = Math.Max(cfg.ScreenWidth, 1);
            int initH = Math.Max(cfg.ScreenHeight, 1);
            Screen.SetInitialSize(initW, initH);
            SyncDisplayMetrics(initW, initH, force: true);
            SeedDefaultInputAxes();
            SeedBuiltinResources(cfg.Builtins);

            ProjectInfo.BuildScenes.Clear();
            foreach (var s in cfg.BuildScenes)
                ProjectInfo.BuildScenes.Add((s.Path, ""));

            UnityEditor.PlayerSettings.ClearPreloadedCache();
            UnityEditor.PlayerSettings.s_PreloadedRefs.Clear();
            foreach (var p in cfg.PreloadedAssets)
            {
                if (!string.IsNullOrEmpty(p.Guid) && p.FileId != 0)
                    UnityEditor.PlayerSettings.s_PreloadedRefs.Add((p.Guid, p.FileId));
            }

            var gameAssemblies = new List<GameAssembly>();
            foreach (var a in cfg.Assemblies)
            {
                if (string.IsNullOrEmpty(a.Dll) || !File.Exists(a.Dll)) continue;
                var ga = new GameAssembly
                {
                    Name = a.Name,
                    Dll = a.Dll,
                    PluginGuid = a.PluginGuid,
                    Editor = false,
                };
                foreach (var sc in a.Scripts)
                    ga.Scripts.Add((sc.ClassName ?? sc.FileName, sc.Guid, sc.Namespace, sc.FileName));
                gameAssemblies.Add(ga);
            }

            string facadeDir = Directory.Exists(cfg.FacadeDir) ? cfg.FacadeDir : cfg.ManagedDir;
            GameDomain.Load(gameAssemblies, facadeDir, collectible: false);
            InstallNativePluginResolvers();

            EditorSession.IsPlaying = false;
            PlayerLoopDriver.Boot(cfg.FirstScene);

            s_Initialized = true;
            LogInfo($"Unbound.AndroidHost: initialized ({cfg.ProductName}, assemblies={gameAssemblies.Count}, sortingLayers={SortingLayer.s_Layers.Count}, audio={Native.HasAudio}, physx={PhysicsWorld.IsNativeAvailable()}, scene='{cfg.FirstScene}', gpu='{SystemInfo.graphicsDeviceName}', jni={AndroidBridge.IsActive})");
            return 0;
        }
        catch (Exception e)
        {
            LogError($"Unbound.AndroidHost: Initialize failed: {e}");
            return 1;
        }
    }

    [UnmanagedCallersOnly]
    public static int Tick(float deltaTime, int screenWidth, int screenHeight)
    {
        if (!s_Initialized) return 0;
        try
        {
            AndroidBridge.DrainMainThreadActions();

            int w = Math.Max(screenWidth, 1);
            int h = Math.Max(screenHeight, 1);
            SyncDisplayMetrics(w, h, force: false);
            double dt = deltaTime > 0f && float.IsFinite(deltaTime) ? Math.Min(deltaTime, 0.25) : 1.0 / 60.0;

            PollAndApplyTouches(w, h, (float)dt, out float mouseX, out float mouseY, out uint mouseButtons, out int pointerKnown);
            int keyEventCount = PollKeyEvents();
            NativeSetBackButtonLeavesApp(Input.backButtonLeavesApp ? 1 : 0);

            fixed (byte* keysPtr = s_KeyBitmap)
            fixed (KeyEvent* keyEventsPtr = s_FrameKeyEventScratch)
            {
                var input = new FrameInput
                {
                    RealDeltaTime = dt,
                    ScreenWidth = w,
                    ScreenHeight = h,
                    MouseX = mouseX,
                    MouseY = mouseY,
                    MouseButtons = mouseButtons,
                    PointerKnown = pointerKnown,
                    Focused = s_HasFocus ? 1 : 0,
                    Keys = keysPtr,
                    KeyEvents = keyEventCount > 0 ? keyEventsPtr : null,
                    KeyEventCount = keyEventCount,
                    Paced = 1,
                };
                PlayerLoopDriver.Tick(&input);
            }

            NativeSetTargetFrameRate(Application.targetFrameRate);
            SubmitSceneForRender(w, h);
            return PlayerLoopDriver.QuitRequested ? 1 : 0;
        }
        catch (Exception e)
        {
            LogError($"Unbound.AndroidHost: Tick failed: {e}");
            return 0;
        }
    }

    static void SyncDisplayMetrics(int screenWidth, int screenHeight, bool force)
    {
        AndroidDisplayMetrics metrics = default;
        if (NativeGetDisplayMetrics(screenWidth, screenHeight, &metrics) == 0)
            return;
        if (!force
            && metrics.Version == s_LastDisplayMetricsVersion
            && screenWidth == s_LastDisplayMetricsWidth
            && screenHeight == s_LastDisplayMetricsHeight)
        {
            return;
        }
        s_LastDisplayMetricsVersion = metrics.Version;
        s_LastDisplayMetricsWidth = screenWidth;
        s_LastDisplayMetricsHeight = screenHeight;

        int n = Math.Clamp(metrics.CutoutCount, 0, 8);
        Span<Rect> cutouts = stackalloc Rect[n];
        AndroidCutoutRect* src = &metrics.Cutout0;
        for (int i = 0; i < n; i++)
            cutouts[i] = new Rect(src[i].X, src[i].Y, src[i].Width, src[i].Height);

        var safe = metrics.SafeWidth > 0f && metrics.SafeHeight > 0f
            ? new Rect(metrics.SafeX, metrics.SafeY, metrics.SafeWidth, metrics.SafeHeight)
            : new Rect(0f, 0f, screenWidth, screenHeight);
        Screen.SetMobileDisplayMetrics(
            screenWidth,
            screenHeight,
            metrics.Dpi,
            safe,
            cutouts,
            (ScreenOrientation)metrics.Orientation);
    }

    static void PollAndApplyTouches(
        int screenWidth,
        int screenHeight,
        float dt,
        out float mouseX,
        out float mouseY,
        out uint mouseButtons,
        out int pointerKnown)
    {
        bool multiTouch = Input.multiTouchEnabled;
        s_TouchTracker.BeginFrame(dt);

        int polled;
        do
        {
            fixed (AndroidTouchEvent* rawPtr = s_RawTouchScratch)
                polled = NativePollTouches(rawPtr, s_RawTouchScratch.Length);

            for (int i = 0; i < polled; i++)
            {
                var ev = s_RawTouchScratch[i];
                var pos = new Vector2(
                    Math.Clamp(ev.X, 0f, screenWidth),
                    Math.Clamp(screenHeight - ev.Y, 0f, screenHeight));
                var phase = ev.Phase switch
                {
                    0 => TouchPhase.Began,
                    1 => TouchPhase.Moved,
                    3 => TouchPhase.Ended,
                    4 => TouchPhase.Canceled,
                    _ => TouchPhase.Stationary,
                };
                s_TouchTracker.PushEvent(ev.FingerId, phase, pos, multiTouch);
            }
        }
        while (polled == s_RawTouchScratch.Length);

        int outCount = s_TouchTracker.CopyTo(s_TouchOutScratch, multiTouch);
        Input.SetAndroidTouches(new ReadOnlySpan<Touch>(s_TouchOutScratch, 0, outCount));

        // Pick the first living touch (Began/Moved/Stationary) as primary pointer for simulated mouse
        // so lifting finger 0 while finger 1 stays down keeps Mouse0 pressed seamlessly.
        bool anyPrimaryDown = false;
        int primaryIdx = -1;
        for (int i = 0; i < outCount; i++)
        {
            var ph = s_TouchOutScratch[i].phase;
            if (ph is TouchPhase.Began or TouchPhase.Moved or TouchPhase.Stationary)
            {
                if (primaryIdx < 0) primaryIdx = i;
                anyPrimaryDown = true;
            }
        }
        if (primaryIdx < 0 && outCount > 0) primaryIdx = 0;
        if (primaryIdx >= 0)
        {
            var primary = s_TouchOutScratch[primaryIdx];
            s_LastPointerX = primary.position.x;
            s_LastPointerY = screenHeight - primary.position.y;
            s_HasPointerPos = true;
        }

        if (Input.simulateMouseWithTouches && s_HasPointerPos)
        {
            mouseX = s_LastPointerX;
            mouseY = s_LastPointerY;
            mouseButtons = anyPrimaryDown ? 1u : 0u;
            pointerKnown = 1;
        }
        else
        {
            mouseX = 0f;
            mouseY = 0f;
            mouseButtons = 0u;
            pointerKnown = 0;
        }
    }

    static int PollKeyEvents()
    {
        int polled;
        fixed (AndroidKeyEvent* rawPtr = s_RawKeyScratch)
            polled = NativePollKeyEvents(rawPtr, s_RawKeyScratch.Length);
        int outCount = 0;
        for (int i = 0; i < polled; i++)
        {
            int key = s_RawKeyScratch[i].KeyCode;
            bool pressed = s_RawKeyScratch[i].Pressed != 0;
            if (key <= 0 || key >= 512) continue;
            if (pressed) s_KeyBitmap[key >> 3] |= (byte)(1 << (key & 7));
            else s_KeyBitmap[key >> 3] &= (byte)~(1 << (key & 7));
            if (outCount < s_FrameKeyEventScratch.Length)
            {
                s_FrameKeyEventScratch[outCount++] = new KeyEvent
                {
                    Key = key,
                    Pressed = pressed ? 1 : 0,
                };
            }
        }
        return outCount;
    }

    [UnmanagedCallersOnly]
    public static void OnLifecycle(int kind, int value, IntPtr payloadPtr)
    {
        if (!s_Initialized) return;
        try
        {
            switch (kind)
            {
                case 1: // onPause / onResume
                    bool paused = value != 0;
                    if (paused != s_IsPaused)
                    {
                        s_IsPaused = paused;
                        Lifecycle.BroadcastByObject(m => m.OnApplicationPause, paused);
                    }
                    break;
                case 2: // onWindowFocusChanged
                    bool focused = value != 0;
                    s_HasFocus = focused;
                    if (focused != Application.isFocused)
                    {
                        Application.Internal_FocusChanged(focused);
                        Lifecycle.BroadcastByObject(m => m.OnApplicationFocus, focused);
                    }
                    break;
                case 3: // onLowMemory
                    Application.Internal_LowMemory();
                    break;
                case 4: // onNewIntent deep link
                    string uri = payloadPtr == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(payloadPtr) ?? "";
                    if (!string.IsNullOrEmpty(uri))
                        Application.Internal_DeepLink(uri);
                    break;
            }
        }
        catch (Exception e)
        {
            LogError($"Unbound.AndroidHost: OnLifecycle({kind}) failed: {e}");
        }
    }

    [UnmanagedCallersOnly]
    public static void DeliverMessage(IntPtr gameObjectPtr, IntPtr methodPtr, IntPtr messagePtr)
    {
        if (!s_Initialized) return;
        try
        {
            string goName = gameObjectPtr == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(gameObjectPtr) ?? "";
            string method = methodPtr == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(methodPtr) ?? "";
            string msg = messagePtr == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(messagePtr) ?? "";
            if (string.IsNullOrEmpty(goName) || string.IsNullOrEmpty(method)) return;
            var go = GameObject.Find(goName);
            go?.SendMessage(method, msg, SendMessageOptions.DontRequireReceiver);
        }
        catch (Exception e)
        {
            LogError($"Unbound.AndroidHost: DeliverMessage failed: {e}");
        }
    }

    [UnmanagedCallersOnly]
    public static void Shutdown()
    {
        if (!s_Initialized) return;
        try
        {
            PlayerLoopDriver.Quit();
            Transform.SyncJobs();
            TransformWorldNative.DrainLeakedHeaders();
        }
        catch (Exception e)
        {
            LogError($"Unbound.AndroidHost: Shutdown failed: {e}");
        }
        finally
        {
            s_Initialized = false;
        }
    }

    static void InstallNativePluginResolvers()
    {
        var assemblies = GameDomain.Assemblies();
        for (int i = 0; i < assemblies.Count; i++)
        {
            var asm = assemblies[i];
            if (asm == null) continue;
            try
            {
                NativeLibrary.SetDllImportResolver(asm, ResolveGameNativeLibrary);
            }
            catch (InvalidOperationException)
            {
                // Assembly already has a resolver installed.
            }
        }
    }

    static IntPtr ResolveGameNativeLibrary(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (string.IsNullOrEmpty(libraryName)) return IntPtr.Zero;
        byte[] bytes = Encoding.UTF8.GetBytes(libraryName);
        fixed (byte* p = bytes)
        {
            return NativeResolveNativeLibrary(p, bytes.Length);
        }
    }

    static AndroidBootConfig ParseBootConfig(string json)
    {
        var cfg = new AndroidBootConfig();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        static string Str(JsonElement e, string prop, string fallback = "") =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;
        static string? OptStr(JsonElement e, string prop) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int Int(JsonElement e, string prop, int fallback) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : fallback;
        static float Flt(JsonElement e, string prop, float fallback) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out float f) ? f : fallback;
        static bool Bool(JsonElement e, string prop, bool fallback = false) =>
            e.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : fallback;

        cfg.DataDir = Str(root, "dataDir");
        cfg.ManagedDir = Str(root, "managedDir");
        cfg.FacadeDir = Str(root, "facadeDir");
        cfg.ProductName = Str(root, "productName", cfg.ProductName);
        cfg.CompanyName = Str(root, "companyName", cfg.CompanyName);
        cfg.PackageName = Str(root, "packageName", cfg.PackageName);
        cfg.VersionName = Str(root, "versionName", cfg.VersionName);
        cfg.UnityVersion = Str(root, "unityVersion", cfg.UnityVersion);
        cfg.GraphicsDevice = Str(root, "graphicsDevice", cfg.GraphicsDevice);
        cfg.GraphicsDeviceName = Str(root, "graphicsDeviceName");
        cfg.GraphicsDeviceVendor = Str(root, "graphicsDeviceVendor");
        cfg.GraphicsDeviceVersion = Str(root, "graphicsDeviceVersion");
        cfg.GraphicsDeviceVendorId = Int(root, "graphicsDeviceVendorId", 0);
        cfg.GraphicsDeviceId = Int(root, "graphicsDeviceId", 0);
        cfg.OperatingSystem = Str(root, "operatingSystem");
        cfg.DeviceModel = Str(root, "deviceModel");
        cfg.FirstScene = Str(root, "firstScene");
        cfg.ScreenWidth = Int(root, "screenWidth", cfg.ScreenWidth);
        cfg.ScreenHeight = Int(root, "screenHeight", cfg.ScreenHeight);
        cfg.FixedDeltaTime = Flt(root, "fixedDeltaTime", cfg.FixedDeltaTime);
        cfg.MaximumDeltaTime = Flt(root, "maximumDeltaTime", cfg.MaximumDeltaTime);
        cfg.TimeScale = Flt(root, "timeScale", cfg.TimeScale);
        cfg.ColorSpace = Int(root, "colorSpace", 0);
        cfg.TransparencySortMode = Int(root, "transparencySortMode", 0);

        if (root.TryGetProperty("transparencySortAxis", out var axis) && axis.ValueKind == JsonValueKind.Array)
        {
            var vals = new List<float>(3);
            foreach (var v in axis.EnumerateArray())
                if (v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out float f)) vals.Add(f);
            if (vals.Count == 3) cfg.TransparencySortAxis = vals.ToArray();
        }
        if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in tags.EnumerateArray())
                if (v.ValueKind == JsonValueKind.String) cfg.Tags.Add(v.GetString() ?? "");
        }
        if (root.TryGetProperty("layers", out var layers) && layers.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in layers.EnumerateArray())
                if (v.ValueKind == JsonValueKind.String) cfg.Layers.Add(v.GetString() ?? "");
        }
        if (root.TryGetProperty("sortingLayers", out var slayers) && slayers.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in slayers.EnumerateArray())
            {
                cfg.SortingLayers.Add(new AndroidSortingLayerEntry
                {
                    Name = Str(s, "name"),
                    Id = Int(s, "id", 0),
                    Locked = Bool(s, "locked"),
                });
            }
        }
        if (root.TryGetProperty("buildScenes", out var scenes) && scenes.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in scenes.EnumerateArray())
            {
                cfg.BuildScenes.Add(new AndroidSceneEntry
                {
                    Path = Str(s, "path"),
                    PackPath = Str(s, "packPath"),
                });
            }
        }
        if (root.TryGetProperty("assemblies", out var asms) && asms.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in asms.EnumerateArray())
            {
                var entry = new AndroidAssemblyEntry
                {
                    Name = Str(a, "name"),
                    Dll = Str(a, "dll"),
                    PluginGuid = OptStr(a, "pluginGuid"),
                };
                if (a.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sc in scripts.EnumerateArray())
                    {
                        entry.Scripts.Add(new AndroidScriptEntry
                        {
                            FileName = Str(sc, "fileName"),
                            ClassName = OptStr(sc, "className"),
                            Guid = Str(sc, "guid"),
                            Namespace = OptStr(sc, "namespace"),
                        });
                    }
                }
                cfg.Assemblies.Add(entry);
            }
        }
        if (root.TryGetProperty("preloadedAssets", out var preloaded) && preloaded.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in preloaded.EnumerateArray())
            {
                string guid = Str(p, "guid");
                long fileId = p.TryGetProperty("fileId", out var fid) && fid.ValueKind == JsonValueKind.Number && fid.TryGetInt64(out long idVal) ? idVal : 0;
                if (!string.IsNullOrEmpty(guid) && fileId != 0)
                {
                    cfg.PreloadedAssets.Add(new AndroidPreloadedAssetEntry
                    {
                        Guid = guid,
                        FileId = fileId,
                    });
                }
            }
        }
        if (root.TryGetProperty("builtins", out var builtins) && builtins.ValueKind == JsonValueKind.Object)
        {
            foreach (var tableProp in builtins.EnumerateObject())
            {
                if (tableProp.Value.ValueKind != JsonValueKind.Object) continue;
                var table = new Dictionary<string, AndroidBuiltinEntry>(StringComparer.Ordinal);
                foreach (var itemProp in tableProp.Value.EnumerateObject())
                {
                    if (itemProp.Value.ValueKind != JsonValueKind.Object) continue;
                    table[itemProp.Name] = new AndroidBuiltinEntry
                    {
                        Class = Int(itemProp.Value, "class", 0),
                        Name = Str(itemProp.Value, "name"),
                        Path = Str(itemProp.Value, "path"),
                    };
                }
                cfg.Builtins[tableProp.Name] = table;
            }
        }
        return cfg;
    }

    static void SeedDefaultInputAxes()
    {
        Input.ConfigureAxes(new[]
        {
            new Input.InputAxis { Name = "Horizontal", Negative = "left", Positive = "right", AltNegative = "a", AltPositive = "d", Gravity = 3f, Dead = 0.001f, Sensitivity = 3f, Snap = true, Type = 0 },
            new Input.InputAxis { Name = "Vertical", Negative = "down", Positive = "up", AltNegative = "s", AltPositive = "w", Gravity = 3f, Dead = 0.001f, Sensitivity = 3f, Snap = true, Type = 0 },
            new Input.InputAxis { Name = "Fire1", Positive = "left ctrl", AltPositive = "mouse 0", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
            new Input.InputAxis { Name = "Fire2", Positive = "left alt", AltPositive = "mouse 1", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
            new Input.InputAxis { Name = "Fire3", Positive = "left shift", AltPositive = "mouse 2", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
            new Input.InputAxis { Name = "Jump", Positive = "space", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
            new Input.InputAxis { Name = "Mouse X", Sensitivity = 0.1f, Type = 1, Axis = 0 },
            new Input.InputAxis { Name = "Mouse Y", Sensitivity = 0.1f, Type = 1, Axis = 1 },
            new Input.InputAxis { Name = "Mouse ScrollWheel", Sensitivity = 0.1f, Type = 1, Axis = 2 },
            new Input.InputAxis { Name = "Submit", Positive = "return", AltPositive = "space", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
            new Input.InputAxis { Name = "Cancel", Positive = "escape", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
        });
    }

    static void SeedBuiltinResources(Dictionary<string, Dictionary<string, AndroidBuiltinEntry>> builtins)
    {
        const int meshClassId = 43;
        const int shaderClassId = 48;
        const int materialClassId = 21;
        const int spriteClassId = 213;

        // Load the full release-profile built-in resource tables (`unity_builtin_extra` and
        // `unity default resources`) matching desktop `Unbound.Host` so every built-in shader,
        // material (`10754` = `Sprites-Default`, `10720` = `Mobile/Particles/Additive`, etc.),
        // mesh, and uGUI sprite resolves with its exact name and class ID.
        if (builtins != null && builtins.Count > 0)
        {
            foreach (var (kind, table) in builtins)
            {
                var names = kind == "extra" ? BuiltinShaders.ExtraNames : BuiltinShaders.DefaultNames;
                var classes = kind == "extra" ? BuiltinObjects.ExtraClasses : BuiltinObjects.DefaultClasses;
                var paths = kind == "extra" ? BuiltinResources.ExtraPaths : BuiltinResources.DefaultPaths;
                foreach (var (idStr, entry) in table)
                {
                    if (!long.TryParse(idStr, out var fileId)) continue;
                    names[fileId] = entry.Name;
                    classes[fileId] = entry.Class;
                    if (entry.Path.Length > 0) paths[(entry.Path, entry.Class)] = fileId;
                }
            }
        }
        else
        {
            BuiltinObjects.DefaultClasses[10202] = meshClassId;
            BuiltinObjects.DefaultClasses[10206] = meshClassId;
            BuiltinObjects.DefaultClasses[10207] = meshClassId;
            BuiltinObjects.DefaultClasses[10208] = meshClassId;
            BuiltinObjects.DefaultClasses[10209] = meshClassId;
            BuiltinObjects.DefaultClasses[10210] = meshClassId;
            BuiltinResources.DefaultPaths[("Cube.fbx", meshClassId)] = 10202;
            BuiltinResources.DefaultPaths[("Cylinder.fbx", meshClassId)] = 10206;
            BuiltinResources.DefaultPaths[("Sphere.fbx", meshClassId)] = 10207;
            BuiltinResources.DefaultPaths[("Capsule.fbx", meshClassId)] = 10208;
            BuiltinResources.DefaultPaths[("Plane.fbx", meshClassId)] = 10209;
            BuiltinResources.DefaultPaths[("Quad.fbx", meshClassId)] = 10210;
            foreach (long spriteId in new long[] { 10901, 10905, 10907, 10911, 10913, 10915, 10917 })
                BuiltinObjects.ExtraClasses[spriteId] = spriteClassId;
            BuiltinShaders.ExtraNames[10754] = "Sprites-Default";
            BuiltinObjects.ExtraClasses[10754] = materialClassId;
            BuiltinShaders.ExtraNames[10758] = "Sprites-Mask";
            BuiltinObjects.ExtraClasses[10758] = materialClassId;
            BuiltinShaders.ExtraNames[10303] = "Default-Material";
            BuiltinObjects.ExtraClasses[10303] = materialClassId;
            BuiltinShaders.ExtraNames[46] = "Standard";
            BuiltinObjects.ExtraClasses[46] = shaderClassId;
            BuiltinShaders.ExtraNames[10753] = "Sprites/Default";
            BuiltinObjects.ExtraClasses[10753] = shaderClassId;
            BuiltinShaders.ExtraNames[10770] = "UI/Default";
            BuiltinObjects.ExtraClasses[10770] = shaderClassId;
        }

        // Pre-register built-in shaders so `Shader.Find` succeeds immediately without host RPC.
        foreach (var pair in BuiltinShaders.ExtraNames)
        {
            if (BuiltinObjects.ExtraClasses.TryGetValue(pair.Key, out int cls) && cls == shaderClassId && !string.IsNullOrEmpty(pair.Value))
                Shader.Register(BuiltinShaders.ByName(pair.Value));
        }
        foreach (var pair in BuiltinShaders.DefaultNames)
        {
            if (BuiltinObjects.DefaultClasses.TryGetValue(pair.Key, out int cls) && cls == shaderClassId && !string.IsNullOrEmpty(pair.Value))
                Shader.Register(BuiltinShaders.ByName(pair.Value));
        }
    }

    // -------------------------------------------------------------------------
    // Thin Android Render Backend Adapter (shared pipeline in Unbound.MobileHost)
    // -------------------------------------------------------------------------

    static void SubmitSceneForRender(int width, int height) =>
        MobileFramePipeline.SubmitFrame(s_RenderBackend, width, height);

    sealed class AndroidRenderBackend : IMobileRenderBackend
    {
        public bool UseUberLitPacking => false;
        public bool SupportsPassLightingAndShadows => true;

        public void BeginFrame(int width, int height) => NativeBeginFrame();

        public ulong EnsureRenderTarget(RenderTexture rt) => TextureHandles.Of(rt);

        public void BeginPass(
            ulong targetTexId,
            uint targetWidth,
            uint targetHeight,
            bool isOverlay,
            uint clearFlags,
            Color clearColor,
            float* viewProj16,
            Vector3 cameraPos)
        {
            if (targetTexId != 0)
            {
                NativeBeginPassTarget(
                    targetTexId, targetWidth, targetHeight, isOverlay ? 1 : 0,
                    clearFlags, clearColor.r, clearColor.g, clearColor.b, clearColor.a, viewProj16);
            }
            else
            {
                NativeBeginPass(
                    isOverlay ? 1 : 0, clearFlags,
                    clearColor.r, clearColor.g, clearColor.b, clearColor.a, viewProj16);
            }
        }

        public void EndPass() { }

        public void FinishFrame(int displayCameraCount, int activeRendererCount, int opaqueCount, int transparentCount, int worldDraws, int overlayDraws) { }

        public void SortDrawKeys(
            MobileDrawSortKey* keys,
            int count,
            uint* outOpaque,
            out int opaqueCount,
            uint* outTransparent,
            out int transparentCount)
        {
            int opq = 0, trn = 0;
            NativeSortDrawKeys(keys, count, outOpaque, &opq, outTransparent, &trn);
            opaqueCount = opq;
            transparentCount = trn;
        }

        public void SubmitPassLighting(in MobileSceneLightingInput input, MobileRawSceneLight* lights, int lightCount)
        {
            MobileSceneLightingInput copy = input;
            NativeBuildAndSetPassLighting(&copy, lights, lightCount);
        }

        public MobilePackedMaterialMeta? GetPackedMaterialMeta(Material? mat) => null;

        public int EmitMeshSubmesh(
            Mesh mesh,
            int subMeshIndex,
            Material? mat,
            Texture? overrideTexture,
            Color color,
            in Matrix4x4 model,
            int queue,
            bool isDynamic,
            bool castShadows,
            bool receiveShadows,
            in MobileMaterialResolution resolved)
        {
            if (subMeshIndex >= mesh.m_SubMeshes.Count) return 0;
            var indices = mesh.m_SubMeshes[subMeshIndex].Indices;
            if (indices == null || indices.Length < 3) return 0;

            float* modelBuf = stackalloc float[16];
            float* colorBuf = stackalloc float[4];
            float* outlineBuf = stackalloc float[4];
            float* sdfBuf = stackalloc float[4];

            MobileMath.WriteMatrixColumnMajor(in model, modelBuf);
            colorBuf[0] = resolved.Tint.r; colorBuf[1] = resolved.Tint.g; colorBuf[2] = resolved.Tint.b; colorBuf[3] = resolved.Tint.a;
            outlineBuf[0] = resolved.OutlineOrEmission.r; outlineBuf[1] = resolved.OutlineOrEmission.g; outlineBuf[2] = resolved.OutlineOrEmission.b; outlineBuf[3] = resolved.OutlineOrEmission.a;
            sdfBuf[0] = resolved.ModeParams.x; sdfBuf[1] = resolved.ModeParams.y; sdfBuf[2] = resolved.ModeParams.z; sdfBuf[3] = resolved.ModeParams.w;

            ulong texId = resolved.Texture != null ? TextureHandles.Of(resolved.Texture) : 0UL;
            ulong stateFlags = resolved.StateFlags;
            uint mode = resolved.Mode;
            bool isLit3D = mode == MobileDrawState.DrawModeLit3D;
            ulong bumpTexId = 0;
            float* pbrExtraBuf = stackalloc float[4];

            if (isLit3D)
            {
                MobileMaterialResolver.ResolveLit3DPbr(mat, null, queue, out var pbr);
                if (pbr.BumpMap != null)
                    bumpTexId = TextureHandles.Of(pbr.BumpMap);
                if (pbr.EmissionEnabled)
                {
                    outlineBuf[0] = pbr.EmissionLinear.r;
                    outlineBuf[1] = pbr.EmissionLinear.g;
                    outlineBuf[2] = pbr.EmissionLinear.b;
                    outlineBuf[3] = 1f;
                }

                sdfBuf[0] = pbr.Metallic;
                sdfBuf[1] = pbr.Smoothness;
                sdfBuf[2] = bumpTexId != 0 ? pbr.NormalScale : 0f;
                sdfBuf[3] = 0f;
                pbrExtraBuf[0] = receiveShadows ? 1f : 0f;
                pbrExtraBuf[1] = bumpTexId != 0 ? 1f : 0f;
                pbrExtraBuf[2] = pbr.AlphaCutoff;
                pbrExtraBuf[3] = pbr.IsLegacyBlinn ? 1f : 0f;

                stateFlags |= MobileDrawState.StateLit3DPipeline;
                if (castShadows && queue <= 2500) stateFlags |= MobileDrawState.StateCastShadows;
                if (receiveShadows) stateFlags |= MobileDrawState.StateReceiveShadows;
            }

            if (!isDynamic && isLit3D)
            {
                ulong meshId = ((ulong)(uint)mesh.GetInstanceID() << 20) | ((uint)subMeshIndex & 0xFFFFFu);
                if (meshId == 0) meshId = 1;
                bool needUpload = !s_UploadedMeshes.TryGetValue(meshId, out var ver)
                    || ver.PosVer != mesh.m_PositionsVersion
                    || ver.IdxVer != mesh.m_IndicesVersion
                    || ver.SyncVer != mesh.m_SyncVersion;
                if (needUpload)
                {
                    MobileFramePipeline.PackMeshVertices(mesh, subMeshIndex, indices, out uint vCount, out uint iCount);
                    s_UploadedMeshes[meshId] = (mesh.m_PositionsVersion, mesh.m_IndicesVersion, mesh.m_SyncVersion);
                    fixed (float* vPtr = MobileFramePipeline.VertexScratch)
                    fixed (uint* iPtr = MobileFramePipeline.IndexScratch)
                        NativeSubmitDrawPbr(meshId, texId, bumpTexId, mode, stateFlags, vPtr, vCount, iPtr, iCount, modelBuf, colorBuf, outlineBuf, sdfBuf, pbrExtraBuf, null);
                }
                else
                {
                    NativeSubmitDrawPbr(meshId, texId, bumpTexId, mode, stateFlags, null, 0, null, 0, modelBuf, colorBuf, outlineBuf, sdfBuf, pbrExtraBuf, null);
                }
            }
            else if (isLit3D)
            {
                MobileFramePipeline.PackMeshVertices(mesh, subMeshIndex, indices, out uint vCount, out uint iCount);
                fixed (float* vPtr = MobileFramePipeline.VertexScratch)
                fixed (uint* iPtr = MobileFramePipeline.IndexScratch)
                    NativeSubmitDrawPbr(0, texId, bumpTexId, mode, stateFlags, vPtr, vCount, iPtr, iCount, modelBuf, colorBuf, outlineBuf, sdfBuf, pbrExtraBuf, null);
            }
            else
            {
                MobileFramePipeline.PackMeshVertices(mesh, subMeshIndex, indices, out uint vCount, out uint iCount);
                fixed (float* vPtr = MobileFramePipeline.VertexScratch)
                fixed (uint* iPtr = MobileFramePipeline.IndexScratch)
                    NativeSubmitDraw(0, texId, mode, stateFlags, vPtr, vCount, iPtr, iCount, modelBuf, colorBuf, outlineBuf, sdfBuf, null);
            }
            return 1;
        }

        public int EmitSprite(SpriteRenderer sr, Material? mat, in MobileMaterialResolution resolved)
        {
            var sprite = sr.sprite;
            if (sprite == null) return 0;
            var tex = sprite.texture;
            float texW = tex != null && tex.width > 0 ? tex.width : 1f;
            float texH = tex != null && tex.height > 0 ? tex.height : 1f;
            Rect r = sprite.rect;
            float ppu = sprite.pixelsPerUnit > 0f ? sprite.pixelsPerUnit : 100f;
            float w = sr.drawMode == SpriteDrawMode.Simple ? r.width / ppu : sr.size.x;
            float h = sr.drawMode == SpriteDrawMode.Simple ? r.height / ppu : sr.size.y;
            if (w <= 0f || h <= 0f) return 0;

            Vector2 pivotNorm = r.width > 0f && r.height > 0f
                ? new Vector2(sprite.pivot.x / r.width, sprite.pivot.y / r.height)
                : new Vector2(0.5f, 0.5f);
            float x0 = -pivotNorm.x * w, x1 = x0 + w;
            float y0 = -pivotNorm.y * h, y1 = y0 + h;
            float u0 = r.x / texW, v0 = r.y / texH;
            float u1 = (r.x + r.width) / texW, v1 = (r.y + r.height) / texH;
            if (sr.flipX) (u0, u1) = (u1, u0);
            if (sr.flipY) (v0, v1) = (v1, v0);

            MobileFramePipeline.EnsureVertexScratch(4);
            MobileFramePipeline.EnsureIndexScratch(6);
            MobileFramePipeline.WriteQuadVertex(0, x0, y0, 0f, u0, v0);
            MobileFramePipeline.WriteQuadVertex(1, x1, y0, 0f, u1, v0);
            MobileFramePipeline.WriteQuadVertex(2, x1, y1, 0f, u1, v1);
            MobileFramePipeline.WriteQuadVertex(3, x0, y1, 0f, u0, v1);
            var idx = MobileFramePipeline.IndexScratch;
            idx[0] = 0; idx[1] = 1; idx[2] = 2; idx[3] = 0; idx[4] = 2; idx[5] = 3;

            uint mode = resolved.Mode;
            ulong texId = resolved.Texture != null ? TextureHandles.Of(resolved.Texture) : 0UL;

            float* modelBuf = stackalloc float[16];
            float* colorBuf = stackalloc float[4];
            float* outlineBuf = stackalloc float[4];
            float* sdfBuf = stackalloc float[4];
            var localToWorld = sr.transform.localToWorldMatrix;
            MobileMath.WriteMatrixColumnMajor(in localToWorld, modelBuf);
            colorBuf[0] = resolved.Tint.r; colorBuf[1] = resolved.Tint.g; colorBuf[2] = resolved.Tint.b; colorBuf[3] = resolved.Tint.a;
            outlineBuf[0] = resolved.OutlineOrEmission.r; outlineBuf[1] = resolved.OutlineOrEmission.g; outlineBuf[2] = resolved.OutlineOrEmission.b; outlineBuf[3] = resolved.OutlineOrEmission.a;
            sdfBuf[0] = resolved.ModeParams.x; sdfBuf[1] = resolved.ModeParams.y; sdfBuf[2] = resolved.ModeParams.z; sdfBuf[3] = resolved.ModeParams.w;

            fixed (float* vPtr = MobileFramePipeline.VertexScratch)
            fixed (uint* iPtr = MobileFramePipeline.IndexScratch)
                NativeSubmitDraw(0, texId, mode, resolved.StateFlags, vPtr, 4, iPtr, 6, modelBuf, colorBuf, outlineBuf, sdfBuf, null);
            return 1;
        }

        public int EmitParticleGeometry(ParticleSystemRenderer.Geometry geom, Material? mat, in MobileMaterialResolution resolved)
        {
            if (geom.VertexCount <= 0 || geom.IndexCount < 3) return 0;
            MobileFramePipeline.PackParticleGeometry(geom, out uint vCount, out uint iCount);
            return SubmitDynamicUnlitDraw(Matrix4x4.identity, in resolved, vCount, iCount);
        }

        public int EmitLineStrip(LineStrip strip, Material? mat, in MobileMaterialResolution resolved)
        {
            if (strip.VertexCount <= 0 || strip.IndexCount < 3) return 0;
            MobileFramePipeline.PackLineStrip(strip, out uint vCount, out uint iCount);
            return SubmitDynamicUnlitDraw(Matrix4x4.identity, in resolved, vCount, iCount);
        }

        static int SubmitDynamicUnlitDraw(in Matrix4x4 model, in MobileMaterialResolution resolved, uint vCount, uint iCount)
        {
            uint mode = resolved.Mode;
            ulong texId = resolved.Texture != null ? TextureHandles.Of(resolved.Texture) : 0UL;
            float* modelBuf = stackalloc float[16];
            float* colorBuf = stackalloc float[4];
            float* outlineBuf = stackalloc float[4];
            float* sdfBuf = stackalloc float[4];
            MobileMath.WriteMatrixColumnMajor(in model, modelBuf);
            colorBuf[0] = resolved.Tint.r; colorBuf[1] = resolved.Tint.g; colorBuf[2] = resolved.Tint.b; colorBuf[3] = resolved.Tint.a;
            outlineBuf[0] = resolved.OutlineOrEmission.r; outlineBuf[1] = resolved.OutlineOrEmission.g; outlineBuf[2] = resolved.OutlineOrEmission.b; outlineBuf[3] = resolved.OutlineOrEmission.a;
            sdfBuf[0] = resolved.ModeParams.x; sdfBuf[1] = resolved.ModeParams.y; sdfBuf[2] = resolved.ModeParams.z; sdfBuf[3] = resolved.ModeParams.w;

            fixed (float* vPtr = MobileFramePipeline.VertexScratch)
            fixed (uint* iPtr = MobileFramePipeline.IndexScratch)
                NativeSubmitDraw(0, texId, mode, resolved.StateFlags, vPtr, vCount, iPtr, iCount, modelBuf, colorBuf, outlineBuf, sdfBuf, null);
            return 1;
        }

        public int EmitSkybox(in ShaderLab.MobileSkyboxParams sky)
        {
            if (!s_SkyboxMeshesUploaded)
            {
                s_SkyboxMeshesUploaded = true;
                NativeEnsureSkyboxMeshes(SkyboxCubeMeshId, SkyboxFaceMeshBaseId);
            }

            float* modelBuf = stackalloc float[16];
            float* colorBuf = stackalloc float[4];
            float* outlineBuf = stackalloc float[4];
            float* sdfBuf = stackalloc float[4];
            var scaleVec = new Vector3(sky.CubeScale, sky.CubeScale, sky.CubeScale);

            if (sky.Kind == MobileSkyboxKind.Procedural)
            {
                var model = Matrix4x4.TRS(sky.CameraPos, Quaternion.identity, scaleVec);
                MobileMath.WriteMatrixColumnMajor(in model, modelBuf);
                colorBuf[0] = sky.SkyTint.r; colorBuf[1] = sky.SkyTint.g; colorBuf[2] = sky.SkyTint.b; colorBuf[3] = sky.Exposure;
                outlineBuf[0] = sky.GroundColor.r; outlineBuf[1] = sky.GroundColor.g; outlineBuf[2] = sky.GroundColor.b; outlineBuf[3] = sky.AtmosphereThickness;
                sdfBuf[0] = sky.SunDisk; sdfBuf[1] = sky.SunConvergence; sdfBuf[2] = sky.SunIntensity; sdfBuf[3] = 0f;
                float* sunBuf = stackalloc float[4];
                sunBuf[0] = sky.ToSun.x; sunBuf[1] = sky.ToSun.y; sunBuf[2] = sky.ToSun.z; sunBuf[3] = sky.SunSize;
                NativeSubmitDrawPbr(SkyboxCubeMeshId, 0, 0, MobileDrawState.DrawModeSkyboxProcedural, MobileDrawState.SkyboxStateFlags, null, 0, null, 0, modelBuf, colorBuf, outlineBuf, sdfBuf, sunBuf, null);
                return 1;
            }

            var rotModel = Matrix4x4.TRS(sky.CameraPos, Quaternion.Euler(0f, -sky.RotationDeg, 0f), scaleVec);
            MobileMath.WriteMatrixColumnMajor(in rotModel, modelBuf);
            colorBuf[0] = sky.Tint.r; colorBuf[1] = sky.Tint.g; colorBuf[2] = sky.Tint.b; colorBuf[3] = 1f;
            outlineBuf[0] = 0f; outlineBuf[1] = 0f; outlineBuf[2] = 0f; outlineBuf[3] = 0f;
            sdfBuf[0] = sky.Exposure; sdfBuf[1] = 0f; sdfBuf[2] = 0f; sdfBuf[3] = 0f;

            if (sky.Kind == MobileSkyboxKind.SixSided)
            {
                for (int f = 0; f < 6; f++)
                {
                    var faceTex = ShaderLab.GetSkyboxFaceTexture(sky.Material, f);
                    ulong faceTexId = faceTex != null ? TextureHandles.Of(faceTex) : 0UL;
                    NativeSubmitDraw(SkyboxFaceMeshBaseId + (ulong)f, faceTexId, MobileDrawState.DrawModeSkyboxSixSided, MobileDrawState.SkyboxStateFlags, null, 0, null, 0, modelBuf, colorBuf, outlineBuf, sdfBuf, null);
                }
                return 6;
            }

            ulong panoTexId = sky.PanoramicTex != null ? TextureHandles.Of(sky.PanoramicTex) : 0UL;
            if (panoTexId == 0) return 0;
            NativeSubmitDraw(SkyboxCubeMeshId, panoTexId, MobileDrawState.DrawModeSkyboxPanoramic, MobileDrawState.SkyboxStateFlags, null, 0, null, 0, modelBuf, colorBuf, outlineBuf, sdfBuf, null);
            return 1;
        }

        public int EmitCanvasSubmesh(
            CanvasRenderer cr,
            Mesh mesh,
            int subMeshIndex,
            int[] indices,
            in Matrix4x4 model,
            in MobileMaterialResolution resolved,
            bool hasClip,
            float clipMinX,
            float clipMinY,
            float clipMaxX,
            float clipMaxY)
        {
            ulong texId = resolved.Texture != null ? TextureHandles.Of(resolved.Texture) : 0UL;
            float* modelBuf = stackalloc float[16];
            float* colorBuf = stackalloc float[4];
            float* outlineBuf = stackalloc float[4];
            float* sdfBuf = stackalloc float[4];
            float* clipBuf = stackalloc float[4];
            float* clipPtr = null;
            if (hasClip)
            {
                clipBuf[0] = clipMinX; clipBuf[1] = clipMinY; clipBuf[2] = clipMaxX; clipBuf[3] = clipMaxY;
                clipPtr = clipBuf;
            }
            MobileMath.WriteMatrixColumnMajor(in model, modelBuf);
            colorBuf[0] = resolved.Tint.r; colorBuf[1] = resolved.Tint.g; colorBuf[2] = resolved.Tint.b; colorBuf[3] = resolved.Tint.a;
            outlineBuf[0] = resolved.OutlineOrEmission.r; outlineBuf[1] = resolved.OutlineOrEmission.g; outlineBuf[2] = resolved.OutlineOrEmission.b; outlineBuf[3] = resolved.OutlineOrEmission.a;
            sdfBuf[0] = resolved.ModeParams.x; sdfBuf[1] = resolved.ModeParams.y; sdfBuf[2] = resolved.ModeParams.z; sdfBuf[3] = resolved.ModeParams.w;

            MobileFramePipeline.PackMeshVertices(mesh, subMeshIndex, indices, out uint vCount, out uint iCount);
            fixed (float* vPtr = MobileFramePipeline.VertexScratch)
            fixed (uint* iPtr = MobileFramePipeline.IndexScratch)
                NativeSubmitDraw(0, texId, resolved.Mode, resolved.StateFlags, vPtr, vCount, iPtr, iCount, modelBuf, colorBuf, outlineBuf, sdfBuf, clipPtr);
            return 1;
        }
    }
}
