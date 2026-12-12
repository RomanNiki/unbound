using System.Runtime.InteropServices;
using Unbound.Runtime;

namespace Unbound.IosHost
{
    /// <summary>
    /// Populates the 15 <see cref="NativeApi"/> audio function pointers backed by
    /// <c>crates/unbound-ios/src/audio.rs</c> (CoreAudio <c>AudioQueue</c> <c>DeviceOpener</c>
    /// driving the unified <c>f32</c> <c>unbound-audio</c> engine).
    /// </summary>
    internal static unsafe class IosAudioBridge
    {
        [DllImport("__Internal")]
        static extern int unbound_ios_audio_import_clip(ulong handle, byte* guid, int guidLen, AudioClipInfo* outInfo);

        [DllImport("__Internal")]
        static extern int unbound_ios_audio_decode_clip(ulong handle, byte* data, int len, int audioType, int headerOnly, AudioClipInfo* outInfo);

        [DllImport("__Internal")]
        static extern void unbound_ios_audio_create_clip(ulong handle, int frames, int channels, int frequency, int stream);

        [DllImport("__Internal")]
        static extern int unbound_ios_audio_clip_data(ulong handle, int offsetFrames, float* data, int len, int write);

        [DllImport("__Internal")]
        static extern void unbound_ios_audio_release_clip(ulong handle);

        [DllImport("__Internal")]
        static extern int unbound_ios_audio_update_source(ulong handle, AudioSourcePacket* packet);

        [DllImport("__Internal")]
        static extern int unbound_ios_audio_source_command(ulong handle, AudioSourceCommand* cmd);

        [DllImport("__Internal")]
        static extern void unbound_ios_audio_source_state(ulong handle, AudioSourceState* outState);

        [DllImport("__Internal")]
        static extern void unbound_ios_audio_release_source(ulong handle);

        [DllImport("__Internal")]
        static extern void unbound_ios_audio_update_group(ulong handle, float gain, float pitch);

        [DllImport("__Internal")]
        static extern void unbound_ios_audio_frame(AudioFramePacket* packet, AudioStatus* outStatus);

        [DllImport("__Internal")]
        static extern double unbound_ios_audio_dsp_time();

        [DllImport("__Internal")]
        static extern void unbound_ios_audio_advance(double realDelta);

        [DllImport("__Internal")]
        static extern int unbound_ios_audio_output_data(ulong handle, int channel, float* data, int len, int window);

        [DllImport("__Internal")]
        static extern void unbound_ios_audio_set_callback(delegate* unmanaged<int, ulong, float*, int, int, long, void> cb);

        [UnmanagedCallersOnly]
        static int ImportClipTrampoline(ulong handle, byte* guid, int guidLen, AudioClipInfo* outInfo) =>
            unbound_ios_audio_import_clip(handle, guid, guidLen, outInfo);

        [UnmanagedCallersOnly]
        static int DecodeClipTrampoline(ulong handle, byte* data, int len, int audioType, int headerOnly, AudioClipInfo* outInfo) =>
            unbound_ios_audio_decode_clip(handle, data, len, audioType, headerOnly, outInfo);

        [UnmanagedCallersOnly]
        static void CreateClipTrampoline(ulong handle, int frames, int channels, int frequency, int stream) =>
            unbound_ios_audio_create_clip(handle, frames, channels, frequency, stream);

        [UnmanagedCallersOnly]
        static int ClipDataTrampoline(ulong handle, int offsetFrames, float* data, int len, int write) =>
            unbound_ios_audio_clip_data(handle, offsetFrames, data, len, write);

        [UnmanagedCallersOnly]
        static void ReleaseClipTrampoline(ulong handle) =>
            unbound_ios_audio_release_clip(handle);

        [UnmanagedCallersOnly]
        static int UpdateSourceTrampoline(ulong handle, AudioSourcePacket* packet) =>
            unbound_ios_audio_update_source(handle, packet);

        [UnmanagedCallersOnly]
        static int SourceCommandTrampoline(ulong handle, AudioSourceCommand* cmd) =>
            unbound_ios_audio_source_command(handle, cmd);

        [UnmanagedCallersOnly]
        static void SourceStateTrampoline(ulong handle, AudioSourceState* outState) =>
            unbound_ios_audio_source_state(handle, outState);

        [UnmanagedCallersOnly]
        static void ReleaseSourceTrampoline(ulong handle) =>
            unbound_ios_audio_release_source(handle);

        [UnmanagedCallersOnly]
        static void UpdateGroupTrampoline(ulong handle, float gain, float pitch) =>
            unbound_ios_audio_update_group(handle, gain, pitch);

        [UnmanagedCallersOnly]
        static void FrameTrampoline(AudioFramePacket* packet, AudioStatus* outStatus) =>
            unbound_ios_audio_frame(packet, outStatus);

        [UnmanagedCallersOnly]
        static double DspTimeTrampoline() =>
            unbound_ios_audio_dsp_time();

        [UnmanagedCallersOnly]
        static void AdvanceTrampoline(double realDelta) =>
            unbound_ios_audio_advance(realDelta);

        [UnmanagedCallersOnly]
        static int OutputDataTrampoline(ulong handle, int channel, float* data, int len, int window) =>
            unbound_ios_audio_output_data(handle, channel, data, len, window);

        [UnmanagedCallersOnly]
        static void SetCallbackTrampoline(delegate* unmanaged<int, ulong, float*, int, int, long, void> cb) =>
            unbound_ios_audio_set_callback(cb);

        internal static void PopulateApi(ref NativeApi api)
        {
            api.AudioImportClip = &ImportClipTrampoline;
            api.AudioDecodeClip = &DecodeClipTrampoline;
            api.AudioCreateClip = &CreateClipTrampoline;
            api.AudioClipData = &ClipDataTrampoline;
            api.AudioReleaseClip = &ReleaseClipTrampoline;
            api.AudioUpdateSource = &UpdateSourceTrampoline;
            api.AudioSourceCommand = &SourceCommandTrampoline;
            api.AudioSourceState = &SourceStateTrampoline;
            api.AudioReleaseSource = &ReleaseSourceTrampoline;
            api.AudioUpdateGroup = &UpdateGroupTrampoline;
            api.AudioFrame = &FrameTrampoline;
            api.AudioDspTime = &DspTimeTrampoline;
            api.AudioAdvance = &AdvanceTrampoline;
            api.AudioOutputData = &OutputDataTrampoline;
            api.AudioSetCallback = &SetCallbackTrampoline;
        }
    }
}
