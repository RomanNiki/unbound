using System.Runtime.InteropServices;
using Unbound.Runtime;

namespace Unbound.IosHost
{
    /// <summary>
    /// Populates the 15 unified <see cref="NativeApi"/> rendering function pointers backed by
    /// <c>crates/unbound-ios/src/unified_render.rs</c> (shared <c>unbound-render</c> Metal
    /// <c>UnityRenderer</c> + <c>CommandStream</c> with host-precompiled <c>shaders.ushader</c>).
    /// </summary>
    internal static unsafe class IosRenderBridge
    {
        [DllImport("__Internal")]
        static extern void unbound_ios_render_submit_commands(byte* bytes, long length);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_submit_commands_ex(byte* bytes, long length, int endFrames, uint flags);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_upload_mesh(ulong handle, MeshPacket* mesh);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_release_mesh(ulong handle);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_upload_texture(ulong handle, TexturePacket* texture);

        [DllImport("__Internal")]
        static extern int unbound_ios_render_import_texture(ulong handle, byte* guid, int guidLen, ImportedTextureInfo* outInfo);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_release_texture(ulong handle);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_update_material(ulong handle, MaterialPacket* material);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_release_material(ulong handle);

        [DllImport("__Internal")]
        static extern int unbound_ios_render_read_pixels(ulong texture, int x, int y, int width, int height, int isFloat, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern int unbound_ios_render_read_texture(ulong texture, int mip, int layer, int x, int y, int width, int height, int flags, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern int unbound_ios_render_read_buffer(ulong buffer, long offset, long size, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern ulong unbound_ios_render_read_buffer_async(ulong buffer, long offset, long size);

        [DllImport("__Internal")]
        static extern ulong unbound_ios_render_read_texture_async(ulong texture, int mip, int layer, int x, int y, int width, int height, int flags);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_poll_async_readbacks();

        [DllImport("__Internal")]
        static extern int unbound_ios_render_try_take_async_readback(ulong id, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern int unbound_ios_render_wait_async_readback(ulong id, NativeBuffer* outBuf);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_cancel_async_readback(ulong id);

        [DllImport("__Internal")]
        static extern ulong unbound_ios_render_gpu_submitted_frame_id();

        [DllImport("__Internal")]
        static extern ulong unbound_ios_render_gpu_frame_time_ns(ulong gpuFrameId);

        [DllImport("__Internal")]
        static extern ulong unbound_ios_render_graphics_fence_completed();

        [DllImport("__Internal")]
        static extern uint unbound_ios_render_build_and_upload_particle_meshes_batch(void* request);

        [DllImport("__Internal")]
        static extern uint unbound_ios_render_build_and_upload_sprite_batch(void* items, uint itemCount, void* outChunks, uint maxChunks);

        [DllImport("__Internal")]
        static extern void unbound_ios_render_sprite_batch_end_frame(int releaseAll);

        [DllImport("__Internal")]
        static extern uint unbound_ios_render_gpu_shader_caps();

        [DllImport("__Internal")]
        static extern ulong unbound_ios_render_native_texture(ulong texture, int depth);

        [DllImport("__Internal")]
        static extern int unbound_ios_render_external_texture(ulong texture, ulong native, ExternalTextureInfo* info, NativeBuffer* outBuf);

        [UnmanagedCallersOnly]
        static void SubmitCommandsTrampoline(byte* bytes, long length) =>
            unbound_ios_render_submit_commands(bytes, length);

        [UnmanagedCallersOnly]
        static void SubmitCommandsExTrampoline(byte* bytes, long length, int endFrames, uint flags) =>
            unbound_ios_render_submit_commands_ex(bytes, length, endFrames, flags);

        [UnmanagedCallersOnly]
        static void UploadMeshTrampoline(ulong handle, MeshPacket* mesh) =>
            unbound_ios_render_upload_mesh(handle, mesh);

        [UnmanagedCallersOnly]
        static void ReleaseMeshTrampoline(ulong handle) =>
            unbound_ios_render_release_mesh(handle);

        [UnmanagedCallersOnly]
        static void UploadTextureTrampoline(ulong handle, TexturePacket* texture) =>
            unbound_ios_render_upload_texture(handle, texture);

        [UnmanagedCallersOnly]
        static int ImportTextureTrampoline(ulong handle, byte* guid, int guidLen, ImportedTextureInfo* outInfo) =>
            unbound_ios_render_import_texture(handle, guid, guidLen, outInfo);

        [UnmanagedCallersOnly]
        static void ReleaseTextureTrampoline(ulong handle) =>
            unbound_ios_render_release_texture(handle);

        [UnmanagedCallersOnly]
        static void UpdateMaterialTrampoline(ulong handle, MaterialPacket* material) =>
            unbound_ios_render_update_material(handle, material);

        [UnmanagedCallersOnly]
        static void ReleaseMaterialTrampoline(ulong handle) =>
            unbound_ios_render_release_material(handle);

        [UnmanagedCallersOnly]
        static int ReadPixelsTrampoline(ulong texture, int x, int y, int width, int height, int isFloat, NativeBuffer* outBuf) =>
            unbound_ios_render_read_pixels(texture, x, y, width, height, isFloat, outBuf);

        [UnmanagedCallersOnly]
        static int ReadTextureTrampoline(ulong texture, int mip, int layer, int x, int y, int width, int height, int flags, NativeBuffer* outBuf) =>
            unbound_ios_render_read_texture(texture, mip, layer, x, y, width, height, flags, outBuf);

        [UnmanagedCallersOnly]
        static int ReadBufferTrampoline(ulong buffer, long offset, long size, NativeBuffer* outBuf) =>
            unbound_ios_render_read_buffer(buffer, offset, size, outBuf);

        [UnmanagedCallersOnly]
        static ulong ReadBufferAsyncTrampoline(ulong buffer, long offset, long size) =>
            unbound_ios_render_read_buffer_async(buffer, offset, size);

        [UnmanagedCallersOnly]
        static ulong ReadTextureAsyncTrampoline(ulong texture, int mip, int layer, int x, int y, int width, int height, int flags) =>
            unbound_ios_render_read_texture_async(texture, mip, layer, x, y, width, height, flags);

        [UnmanagedCallersOnly]
        static void PollAsyncReadbacksTrampoline() =>
            unbound_ios_render_poll_async_readbacks();

        [UnmanagedCallersOnly]
        static int TryTakeAsyncReadbackTrampoline(ulong id, NativeBuffer* outBuf) =>
            unbound_ios_render_try_take_async_readback(id, outBuf);

        [UnmanagedCallersOnly]
        static int WaitAsyncReadbackTrampoline(ulong id, NativeBuffer* outBuf) =>
            unbound_ios_render_wait_async_readback(id, outBuf);

        [UnmanagedCallersOnly]
        static void CancelAsyncReadbackTrampoline(ulong id) =>
            unbound_ios_render_cancel_async_readback(id);

        [UnmanagedCallersOnly]
        static ulong GpuSubmittedFrameIdTrampoline() =>
            unbound_ios_render_gpu_submitted_frame_id();

        [UnmanagedCallersOnly]
        static ulong GpuFrameTimeNsTrampoline(ulong gpuFrameId) =>
            unbound_ios_render_gpu_frame_time_ns(gpuFrameId);

        [UnmanagedCallersOnly]
        static ulong GraphicsFenceCompletedTrampoline() =>
            unbound_ios_render_graphics_fence_completed();

        [UnmanagedCallersOnly]
        static uint BuildAndUploadParticleMeshesBatchTrampoline(void* request) =>
            unbound_ios_render_build_and_upload_particle_meshes_batch(request);

        [UnmanagedCallersOnly]
        static uint BuildAndUploadSpriteBatchTrampoline(void* items, uint itemCount, void* outChunks, uint maxChunks) =>
            unbound_ios_render_build_and_upload_sprite_batch(items, itemCount, outChunks, maxChunks);

        [UnmanagedCallersOnly]
        static void SpriteBatchEndFrameTrampoline(int releaseAll) =>
            unbound_ios_render_sprite_batch_end_frame(releaseAll);

        [UnmanagedCallersOnly]
        static uint GpuShaderCapsTrampoline() => unbound_ios_render_gpu_shader_caps();

        [UnmanagedCallersOnly]
        static ulong NativeTextureTrampoline(ulong texture, int depth) =>
            unbound_ios_render_native_texture(texture, depth);

        [UnmanagedCallersOnly]
        static int ExternalTextureTrampoline(ulong texture, ulong native, ExternalTextureInfo* info, NativeBuffer* outBuf) =>
            unbound_ios_render_external_texture(texture, native, info, outBuf);

        internal static void PopulateApi(ref NativeApi api)
        {
            api.SubmitCommands = &SubmitCommandsTrampoline;
            api.SubmitCommandsEx = &SubmitCommandsExTrampoline;
            api.UploadMesh = &UploadMeshTrampoline;
            api.ReleaseMesh = &ReleaseMeshTrampoline;
            api.UploadTexture = &UploadTextureTrampoline;
            api.ImportTexture = &ImportTextureTrampoline;
            api.ReleaseTexture = &ReleaseTextureTrampoline;
            api.UpdateMaterial = &UpdateMaterialTrampoline;
            api.ReleaseMaterial = &ReleaseMaterialTrampoline;
            api.ReadPixels = &ReadPixelsTrampoline;
            api.ReadTexture = &ReadTextureTrampoline;
            api.ReadBuffer = &ReadBufferTrampoline;
            api.ReadBufferAsync = &ReadBufferAsyncTrampoline;
            api.ReadTextureAsync = &ReadTextureAsyncTrampoline;
            api.PollAsyncReadbacks = &PollAsyncReadbacksTrampoline;
            api.TryTakeAsyncReadback = &TryTakeAsyncReadbackTrampoline;
            api.WaitAsyncReadback = &WaitAsyncReadbackTrampoline;
            api.CancelAsyncReadback = &CancelAsyncReadbackTrampoline;
            api.GpuSubmittedFrameId = &GpuSubmittedFrameIdTrampoline;
            api.GpuFrameTimeNs = &GpuFrameTimeNsTrampoline;
            api.GraphicsFenceCompleted = &GraphicsFenceCompletedTrampoline;
            api.BuildAndUploadParticleMeshesBatch = &BuildAndUploadParticleMeshesBatchTrampoline;
            api.BuildAndUploadSpriteBatch = &BuildAndUploadSpriteBatchTrampoline;
            api.SpriteBatchEndFrame = &SpriteBatchEndFrameTrampoline;
            api.GpuShaderCaps = &GpuShaderCapsTrampoline;
            api.NativeTexture = &NativeTextureTrampoline;
            api.ExternalTexture = &ExternalTextureTrampoline;
        }
    }
}
