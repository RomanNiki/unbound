using System.Runtime.InteropServices;
using Unbound.Runtime;

namespace Unbound.IosHost
{
    /// <summary>
    /// Populates the 12 unified <see cref="NativeApi"/> rendering function pointers backed by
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
            api.GpuShaderCaps = &GpuShaderCapsTrampoline;
            api.NativeTexture = &NativeTextureTrampoline;
            api.ExternalTexture = &ExternalTextureTrampoline;
        }
    }
}
