using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>A byte buffer owned by the native side; release it with <see cref="Native.Free"/>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeBuffer
    {
        internal byte* Data;
        internal long Length;
    }

    /// <summary>A legacy glyph bitmap in pixels, with its logical top after bitmap synthesis.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GlyphInfo
    {
        internal float Advance;
        internal int Left;
        internal float Top;
        internal int Width;
        internal int Height;
    }

    /// <summary>A TextCore glyph: FreeType's metrics in pixels, its atlas rect size and the padding
    /// around rendered distance fields (see <see cref="NativeApi.FontRenderGlyph"/>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct TextCoreGlyphInfo
    {
        internal float Width;
        internal float Height;
        internal float BearingX;
        internal float BearingY;
        internal float Advance;
        internal int RectWidth;
        internal int RectHeight;
        internal int Padding;
    }

    internal static unsafe class Native
    {
        static NativeApi s_Api;
        static bool s_Ready;

        internal static void Initialize(NativeApi* api)
        {
            if (api->Version != NativeApi.CurrentVersion)
                throw new InvalidOperationException($"native API version {api->Version}, managed expects {NativeApi.CurrentVersion}");
            bool wasReady = s_Ready;
            s_Api = *api;
            s_Ready = true;
            if (wasReady)
            {
                GfxStream.ResetSessionStrings();
                AssetDatabaseRuntime.ClearInfoCache();
            }
            if (s_Api.JobsApi != null) Jobs.JobSystem.Install(s_Api.JobsApi());
            if (s_Api.WorldApi != null) TransformWorldNative.Install(s_Api.WorldApi());
            // Scene and prefab instances of ScriptedImporter prefabs expand from documents this writes.
            if (s_Api.SetDocumentSource != null && s_DocumentSource != null) s_Api.SetDocumentSource(s_DocumentSource);
        }

        static delegate* unmanaged<byte*, int, void*, int> s_DocumentSource;

        /// <summary>Registers the Editor-side document source callback used for ScriptedImporter prefab expansion.</summary>
        internal static void RegisterDocumentSource(delegate* unmanaged<byte*, int, void*, int> fn)
        {
            s_DocumentSource = fn;
            if (s_Ready && s_Api.SetDocumentSource != null && fn != null) s_Api.SetDocumentSource(fn);
        }

        /// <summary>Appends to the sink of a native call to <see cref="ImportedPrefabDocuments.Write"/>.</summary>
        internal static void WriteDocumentSource(void* sink, byte* bytes, int length)
        {
            var fn = s_Api.DocumentSourceWrite;
            if (s_Ready && fn != null) fn(sink, bytes, length);
        }

        internal static bool IsReady => s_Ready;

        internal static bool HasAudio => s_Ready && s_Api.AudioFrame != null;

        internal static bool DecodeBlockTexel(int format, byte* block, uint index, UnityEngine.Color* pixel)
        {
            var fn = s_Api.DecodeBlockTexel;
            return s_Ready && fn != null && fn(format, block, index, (float*)pixel) != 0;
        }

        internal static void Log(int level, string text)
        {
            var fn = s_Ready ? s_Api.Log : null;
            if (fn == null)
            {
                Console.Error.WriteLine(text);
                return;
            }
            // Every Debug.Log line comes here: short ones are encoded on the stack.
            int max = Encoding.UTF8.GetMaxByteCount(text.Length);
            byte[] rented = null;
            Span<byte> buffer = max <= 1024 ? stackalloc byte[1024] : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(max));
            int length = Encoding.UTF8.GetBytes(text, buffer);
            fixed (byte* p = buffer) fn(level, p, length);
            if (rented != null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }

        /// <summary>Optional offline control call handler installed by standalone/mobile hosts
        /// (for example iOS `bundle-open` / `bundle-close` / `bundle-cache-form`). Returning
        /// <c>null</c> falls through to the desktop native bridge.</summary>
        internal static Func<string, string, string> CallOverride;

        /// <summary>A control call into the native side. Throws with the native error message.</summary>
        internal static string Call(string method, string request)
        {
            var callOverride = CallOverride;
            if (callOverride != null)
            {
                var answer = callOverride(method, request);
                if (answer != null) return answer;
            }
            var fn = s_Api.Call;
            if (!s_Ready || fn == null) throw new InvalidOperationException("the native side is not connected");
            long started = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try { return CallCore(fn, method, request); }
            finally { if (Trace.PerfOn) Trace.Perf("native " + method, started); }
        }

        static string CallCore(delegate* unmanaged<byte*, int, byte*, int, NativeBuffer*, int> call, string method, string request)
        {
            request ??= "";
            int mMax = Encoding.UTF8.GetMaxByteCount(method.Length);
            int rMax = Encoding.UTF8.GetMaxByteCount(request.Length);
            byte[] mRented = null;
            byte[] rRented = null;
            Span<byte> mBuf = mMax <= 128 ? stackalloc byte[128] : (mRented = System.Buffers.ArrayPool<byte>.Shared.Rent(mMax));
            Span<byte> rBuf = rMax <= 1024 ? stackalloc byte[1024] : (rRented = System.Buffers.ArrayPool<byte>.Shared.Rent(rMax));
            int mLen = Encoding.UTF8.GetBytes(method, mBuf);
            int rLen = Encoding.UTF8.GetBytes(request, rBuf);
            NativeBuffer response;
            int status;
            try
            {
                fixed (byte* mp = mBuf)
                fixed (byte* rp = rBuf)
                    status = call(mp, mLen, rp, rLen, &response);
            }
            finally
            {
                if (mRented != null) System.Buffers.ArrayPool<byte>.Shared.Return(mRented);
                if (rRented != null) System.Buffers.ArrayPool<byte>.Shared.Return(rRented);
            }
            try
            {
                var text = response.Length == 0 ? "" : Encoding.UTF8.GetString(response.Data, (int)response.Length);
                if (status != 0) throw new InvalidOperationException($"native `{method}` failed: {text}");
                return text;
            }
            finally
            {
                Free(response);
            }
        }

        /// <summary>Packs binary byte slices for <see cref="Native.CallBinary"/> without Base64
        /// encoding, or falls back to Base64 strings when <see cref="UseBinary"/> is false (for
        /// mock-only unit tests).</summary>
        internal sealed class BinaryBlobWriter
        {
            readonly MemoryStream m_Stream;
            internal bool UseBinary { get; }

            internal BinaryBlobWriter(bool useBinary)
            {
                UseBinary = useBinary;
                m_Stream = useBinary ? new MemoryStream() : null;
            }

            internal object AddBytes(ReadOnlySpan<byte> bytes)
            {
                if (!UseBinary) return Convert.ToBase64String(bytes);
                int offset = checked((int)m_Stream.Length);
                if (!bytes.IsEmpty) m_Stream.Write(bytes);
                return new { offset, len = bytes.Length };
            }

            internal object AddValues<T>(T[] values) where T : unmanaged =>
                AddBytes(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(values ?? Array.Empty<T>())));

            internal ReadOnlySpan<byte> AsSpan()
            {
                if (m_Stream == null || m_Stream.Length == 0) return ReadOnlySpan<byte>.Empty;
                if (m_Stream.TryGetBuffer(out var segment))
                    return new ReadOnlySpan<byte>(segment.Array, segment.Offset, segment.Count);
                return m_Stream.ToArray();
            }

            internal byte[] ToArray() => m_Stream?.ToArray() ?? Array.Empty<byte>();
        }

        internal static bool HasCallBinary => s_Ready && CallOverride == null && s_Api.CallBinary != null;

        /// <summary>Reads a binary slice descriptor (<c>{ offset, len }</c>) from
        /// <paramref name="blob"/>, or decodes a legacy Base64 string when a JSON-only caller
        /// produced <paramref name="element"/>.</summary>
        internal static byte[] ReadBlobSlice(JsonElement element, byte[] blob)
        {
            if (element.ValueKind == JsonValueKind.String)
                return Convert.FromBase64String(element.GetString());
            int offset = element.GetProperty("offset").GetInt32();
            int len = element.GetProperty("len").GetInt32();
            if (len == 0) return Array.Empty<byte>();
            if (blob == null || offset < 0 || len < 0 || (long)offset + len > blob.Length)
                throw new InvalidOperationException($"binary blob slice {offset}..{(long)offset + len} out of range (blob length {blob?.Length ?? 0})");
            if (offset == 0 && len == blob.Length) return blob;
            var result = new byte[len];
            Buffer.BlockCopy(blob, offset, result, 0, len);
            return result;
        }

        static byte[] CopyAndFreeBinaryResult(string name, int status, NativeBuffer buffer)
        {
            try
            {
                if (status != 0)
                {
                    var msg = buffer.Length > 0 && buffer.Data != null
                        ? Encoding.UTF8.GetString(buffer.Data, checked((int)buffer.Length))
                        : "";
                    throw new InvalidOperationException($"native `{name}` failed: {msg}");
                }
                if (buffer.Length <= 0 || buffer.Data == null) return Array.Empty<byte>();
                return new ReadOnlySpan<byte>(buffer.Data, checked((int)buffer.Length)).ToArray();
            }
            finally
            {
                Free(buffer);
            }
        }

        /// <summary>Decodes one level of block-compressed texture bytes via direct binary FFI
        /// (falling back to legacy JSON <see cref="Call"/> only when a mock lacks the binary pointer).</summary>
        internal static byte[] DecodeBlockTexture(int format, int width, int height, ReadOnlySpan<byte> blocks, bool floats = false, bool eac16 = false)
        {
            var fn = CallOverride == null ? s_Api.TextureDecodeBlocks : null;
            if (s_Ready && fn != null)
            {
                uint flags = (floats ? 1u : 0u) | (eac16 ? 2u : 0u);
                NativeBuffer outBuf = default;
                int status;
                fixed (byte* p = blocks)
                    status = fn(format, (uint)width, (uint)height, flags, p, blocks.Length, &outBuf);
                return CopyAndFreeBinaryResult("texture-decode-blocks", status, outBuf);
            }
            var json = Call("texture-decode-blocks", JsonSerializer.Serialize(new
            {
                format,
                width,
                height,
                data = Convert.ToBase64String(blocks),
                floats,
                eac16,
            }));
            using var doc = JsonDocument.Parse(json);
            return Convert.FromBase64String(doc.RootElement.GetProperty("rgba").GetString());
        }

        /// <summary>Compresses one RGBA8 level to block-compressed bytes via direct binary FFI
        /// (falling back to legacy JSON <see cref="Call"/> only when a mock lacks the binary pointer).</summary>
        internal static byte[] CompressBlockTexture(int format, int width, int height, ReadOnlySpan<byte> rgba,
            bool highQuality = false, bool import = false, int? quality = null, bool srgb = false)
        {
            var fn = CallOverride == null ? s_Api.TextureCompressBlocks : null;
            if (s_Ready && fn != null)
            {
                uint flags = (highQuality ? 1u : 0u) | (import ? 2u : 0u) | (srgb ? 4u : 0u);
                NativeBuffer outBuf = default;
                int status;
                fixed (byte* p = rgba)
                    status = fn(format, (uint)width, (uint)height, flags, quality ?? -1, p, rgba.Length, &outBuf);
                return CopyAndFreeBinaryResult("texture-compress-blocks", status, outBuf);
            }
            var json = Call("texture-compress-blocks", JsonSerializer.Serialize(new
            {
                format,
                width,
                height,
                highQuality,
                import,
                quality,
                srgb,
                data = Convert.ToBase64String(rgba),
            }));
            using var doc = JsonDocument.Parse(json);
            return Convert.FromBase64String(doc.RootElement.GetProperty("blocks").GetString());
        }

        /// <summary>Runs CPU probe light transport integration directly on binary buffers.</summary>
        internal static byte[] LightTransportIntegrate(ulong worldId, int kind, ReadOnlySpan<byte> positions,
            ReadOnlySpan<byte> lightIndices, bool hasLightIndices, uint sampleCount, uint maxBounces,
            float pushoff, bool ignoreEnvironment, int maxLightsPerProbe)
        {
            var fn = CallOverride == null ? s_Api.LightTransportIntegrate : null;
            if (s_Ready && fn != null)
            {
                NativeBuffer outBuf = default;
                int status;
                fixed (byte* posPtr = positions)
                fixed (byte* idxPtr = lightIndices)
                    status = fn(worldId, kind, posPtr, positions.Length,
                        hasLightIndices ? idxPtr : null, hasLightIndices ? lightIndices.Length : -1L,
                        sampleCount, maxBounces, pushoff, ignoreEnvironment ? 1 : 0, maxLightsPerProbe, &outBuf);
                return CopyAndFreeBinaryResult("light-transport-integrate", status, outBuf);
            }
            string kindName = kind switch
            {
                0 => "direct",
                1 => "indirect",
                2 => "validity",
                3 => "occlusion",
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
            string req = JsonSerializer.Serialize(new
            {
                worldId,
                kind = kindName,
                positions = Convert.ToBase64String(positions),
                sampleCount,
                maxBounces,
                pushoff,
                ignoreEnvironment,
                maxLightsPerProbe,
                perProbeLightIndices = hasLightIndices ? Convert.ToBase64String(lightIndices) : null,
            });
            string answer = Call("light-transport-integrate", req);
            using var doc = JsonDocument.Parse(answer);
            return Convert.FromBase64String(doc.RootElement.GetProperty("data").GetString());
        }

        /// <summary>Derings SphericalHarmonicsL2 probes directly on binary float buffers.</summary>
        internal static byte[] LightTransportDering(ReadOnlySpan<byte> shBytes)
        {
            var fn = CallOverride == null ? s_Api.LightTransportDering : null;
            if (s_Ready && fn != null)
            {
                NativeBuffer outBuf = default;
                int status;
                fixed (byte* p = shBytes)
                    status = fn(p, shBytes.Length, &outBuf);
                return CopyAndFreeBinaryResult("light-transport-dering", status, outBuf);
            }
            string req = JsonSerializer.Serialize(new { sh = Convert.ToBase64String(shBytes) });
            string answer = Call("light-transport-dering", req);
            using var doc = JsonDocument.Parse(answer);
            return Convert.FromBase64String(doc.RootElement.GetProperty("data").GetString());
        }

        /// <summary>A control call with JSON metadata plus sidecar binary input and output blobs.</summary>
        internal static string CallBinary(string method, string request, ReadOnlySpan<byte> blob, out byte[] outBlob)
        {
            var fn = CallOverride == null ? s_Api.CallBinary : null;
            if (!s_Ready || fn == null)
                throw new InvalidOperationException("the native side does not support binary calls");
            long started = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                var m = Encoding.UTF8.GetBytes(method);
                var r = Encoding.UTF8.GetBytes(request ?? "");
                NativeBuffer jsonBuf = default, blobBuf = default;
                int status;
                fixed (byte* mp = m)
                fixed (byte* rp = r)
                fixed (byte* bp = blob)
                    status = fn(mp, m.Length, rp, r.Length, bp, blob.Length, &jsonBuf, &blobBuf);
                try
                {
                    var text = jsonBuf.Length > 0 && jsonBuf.Data != null
                        ? Encoding.UTF8.GetString(jsonBuf.Data, checked((int)jsonBuf.Length))
                        : "";
                    if (status != 0) throw new InvalidOperationException($"native `{method}` failed: {text}");
                    outBlob = blobBuf.Length > 0 && blobBuf.Data != null
                        ? new ReadOnlySpan<byte>(blobBuf.Data, checked((int)blobBuf.Length)).ToArray()
                        : Array.Empty<byte>();
                    return text;
                }
                finally
                {
                    Free(jsonBuf);
                    Free(blobBuf);
                }
            }
            finally
            {
                if (Trace.PerfOn) Trace.Perf("native " + method, started);
            }
        }

        internal static void Free(NativeBuffer buffer)
        {
            var fn = s_Api.FreeBuffer;
            if (buffer.Data != null && fn != null) fn(buffer);
        }

        /// <summary>Optional offline YDocument loader installed by standalone/mobile hosts to read
        /// host-packed `.udoc` binary documents without a desktop native bridge.</summary>
        internal static Func<string, System.Collections.Generic.List<YDocument>> DocumentLoaderOverride;

        /// <summary>The resolved documents of a file (`Assets/...` path or 32-hex guid).</summary>
        internal static System.Collections.Generic.List<YDocument> LoadDocuments(string pathOrGuid)
        {
            var loader = DocumentLoaderOverride;
            if (loader != null)
            {
                var docs = loader(pathOrGuid);
                if (docs != null) return docs;
            }
            var fn = s_Api.LoadDocuments;
            if (!s_Ready || fn == null) throw new InvalidOperationException("the native side is not connected");
            var key = Encoding.UTF8.GetBytes(pathOrGuid);
            NativeBuffer buffer;
            int status;
            fixed (byte* k = key) status = fn(k, key.Length, &buffer);
            try
            {
                if (status != 0)
                {
                    var error = buffer.Length == 0 ? "unknown error" : Encoding.UTF8.GetString(buffer.Data, (int)buffer.Length);
                    throw new InvalidOperationException($"loading {pathOrGuid}: {error}");
                }
                return YBinary.DecodeDocuments(buffer.Data, buffer.Length);
            }
            finally
            {
                Free(buffer);
            }
        }

        /// <summary>Attempts to load a single self-contained standalone sub-asset document
        /// (<c>Mesh</c>, <c>AnimationClip</c>, <c>Avatar</c>, <c>Material</c>) from a model or
        /// document file without decoding its full hierarchy. Returns null when the host does not
        /// support <c>subdoc:</c>, the fileID is absent/stripped, or the document is not a
        /// standalone sub-asset.</summary>
        internal static YDocument TryLoadSingleDocument(string guid, long fileId)
        {
            if (string.IsNullOrEmpty(guid) || fileId == 0) return null;
            var loader = DocumentLoaderOverride;
            if (loader != null)
            {
                try
                {
                    var docs = loader($"subdoc:{fileId}:{guid}");
                    return docs != null && docs.Count == 1 ? docs[0] : null;
                }
                catch
                {
                    return null;
                }
            }
            var fn = s_Api.LoadDocuments;
            if (!s_Ready || fn == null) return null;
            var key = Encoding.UTF8.GetBytes($"subdoc:{fileId}:{guid}");
            NativeBuffer buffer;
            int status;
            fixed (byte* k = key) status = fn(k, key.Length, &buffer);
            try
            {
                if (status != 0 || buffer.Length == 0 || buffer.Data == null) return null;
                var docs = YBinary.DecodeDocuments(buffer.Data, buffer.Length);
                return docs != null && docs.Count == 1 ? docs[0] : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                Free(buffer);
            }
        }

        /// <summary>Attempts to load and decode a YAML scene/asset's resolved documents off the
        /// main thread without invoking any main-thread managed callbacks. Returns null when a
        /// main-thread callback is still required or the file cannot be read off-thread.</summary>
        internal static System.Collections.Generic.List<YDocument> TryLoadDocumentsOffMain(string pathOrGuid)
        {
            var fn = s_Api.LoadDocuments;
            if (!s_Ready || fn == null || string.IsNullOrEmpty(pathOrGuid)) return null;
            try
            {
                var key = Encoding.UTF8.GetBytes("offmain:" + pathOrGuid);
                NativeBuffer buffer;
                int status;
                fixed (byte* k = key) status = fn(k, key.Length, &buffer);
                try
                {
                    if (status != 0 || buffer.Length == 0 || buffer.Data == null) return null;
                    return YBinary.DecodeDocuments(buffer.Data, buffer.Length);
                }
                finally
                {
                    Free(buffer);
                }
            }
            catch
            {
                return null;
            }
        }

        internal readonly struct ScenePrefetchResult
        {
            internal readonly ulong Generation;
            internal readonly string[] Guids;
            internal readonly string[] WarmPrefabs;

            internal ScenePrefetchResult(ulong generation, string[] guids, string[] warmPrefabs)
            {
                Generation = generation;
                Guids = guids ?? Array.Empty<string>();
                WarmPrefabs = warmPrefabs ?? Array.Empty<string>();
            }
        }

        static string[] ReadJsonStringArray(System.Text.Json.JsonElement root, string property)
        {
            if (!root.TryGetProperty(property, out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array)
                return Array.Empty<string>();
            int len = arr.GetArrayLength();
            if (len <= 0) return Array.Empty<string>();
            var values = new string[len];
            int idx = 0;
            foreach (var el in arr.EnumerateArray())
                values[idx++] = el.GetString() ?? "";
            return values;
        }

        /// <summary>Pre-warms a scene's flattened YAML documents and transitively referenced
        /// textures, sprite atlas pages, large YAML assets, and audio clips on the native worker
        /// pool. Safe to invoke from a background thread; returns a generation id (to pass to
        /// <see cref="ClearScenePrefetch"/> once the scene load finishes, or 0 when skipped), a
        /// leaf-first list of referenced asset GUIDs for main-thread preload, and any uncached
        /// scripted/postprocessed source prefabs to warm before off-thread scene expansion.</summary>
        internal static ScenePrefetchResult PrefetchSceneAssets(string pathOrGuid, bool packAtlases = false)
        {
            if (!s_Ready || s_Api.Call == null || string.IsNullOrEmpty(pathOrGuid) || UnityEngine.ProjectInfo.IsStandalonePlayer) return default;
            try
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new { key = pathOrGuid, packAtlases });
                var json = Call("scene-prefetch", payload);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                ulong generation = doc.RootElement.TryGetProperty("generation", out var gen) ? gen.GetUInt64() : 0;
                return new ScenePrefetchResult(
                    generation,
                    ReadJsonStringArray(doc.RootElement, "guids"),
                    ReadJsonStringArray(doc.RootElement, "warmPrefabs"));
            }
            catch
            {
                return default;
            }
        }

        /// <summary>Warms a single prefab in the native scene loader's in-memory prefab cache on the
        /// main thread (needed for scripted/postprocessed prefabs before off-thread scene
        /// expansion).</summary>
        internal static bool WarmPrefab(string guid)
        {
            if (!s_Ready || s_Api.Call == null || string.IsNullOrEmpty(guid)) return false;
            try
            {
                return Call("warm-prefab", System.Text.Json.JsonSerializer.Serialize(new { guid })) == "true";
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Pre-warms transitively referenced textures, audio clips, and sprite atlases
        /// for one or more root asset GUIDs on the native worker pool.</summary>
        internal static ulong PrefetchAssets(System.Collections.Generic.IReadOnlyList<string> guids)
        {
            if (!s_Ready || s_Api.Call == null || guids == null || guids.Count == 0 || UnityEngine.ProjectInfo.IsStandalonePlayer) return 0;
            try
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new { guids });
                var json = Call("assets-prefetch", payload);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("generation", out var gen) ? gen.GetUInt64() : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>Pre-warms transitively referenced textures, audio clips, and sprite atlases
        /// for a single root asset GUID on the native worker pool.</summary>
        internal static ulong PrefetchAsset(string guid)
        {
            if (!s_Ready || s_Api.Call == null || string.IsNullOrEmpty(guid) || UnityEngine.ProjectInfo.IsStandalonePlayer) return 0;
            try
            {
                var payload = "{\"guids\":[" + System.Text.Json.JsonSerializer.Serialize(guid) + "]}";
                var json = Call("assets-prefetch", payload);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("generation", out var gen) ? gen.GetUInt64() : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>Drops any unconsumed transient buffers from <see cref="PrefetchSceneAssets"/>
        /// up through <paramref name="generation"/> (0 cancels all active batches and clears the
        /// entire handoff cache).</summary>
        internal static void ClearScenePrefetch(ulong generation = 0)
        {
            if (!s_Ready || s_Api.Call == null || UnityEngine.ProjectInfo.IsStandalonePlayer) return;
            try
            {
                Call("scene-prefetch-clear", generation == 0 ? "{}" : $"{{\"generation\":{generation}}}");
            }
            catch { }
        }

        internal static void SubmitCommands(byte* commands, long length)
        {
            var fn = s_Api.SubmitCommands;
            if (s_Ready && length > 0 && fn != null)
            {
                long t0 = StageProfile.BeginTimestamp();
                fn(commands, length);
                if (t0 != 0L) StageProfile.AddNativeSubmitTicks(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            }
        }

        internal const uint SubmitFlagHasPipelineTag = 1u << 0;
        internal const uint SubmitFlagHasPlugin = 1u << 1;
        internal const uint SubmitFlagPersistentStrings = 1u << 2;
        internal const uint SubmitFlagHasDefines = 1u << 3;
        internal const uint SubmitFlagResetSessionStrings = 1u << 4;

        internal static bool HasSubmitCommandsEx => s_Ready && s_Api.SubmitCommandsEx != null;

        internal static void SubmitCommandsEx(byte* commands, long length, int endFrames, uint flags)
        {
            if (!s_Ready || length <= 0) return;
            var fnEx = s_Api.SubmitCommandsEx;
            if (fnEx != null)
            {
                long t0 = StageProfile.BeginTimestamp();
                fnEx(commands, length, endFrames, flags);
                if (t0 != 0L) StageProfile.AddNativeSubmitTicks(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
                return;
            }
            var fn = s_Api.SubmitCommands;
            if (fn != null)
            {
                long t0 = StageProfile.BeginTimestamp();
                fn(commands, length);
                if (t0 != 0L) StageProfile.AddNativeSubmitTicks(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            }
        }

        /// <summary>The pixels of a rectangle of a texture (0: the screen) after every command so far:
        /// RGBA rows bottom first, 4 bytes per pixel or 4 floats when <paramref name="asFloat"/>;
        /// null without a GPU.</summary>
        internal static byte[] ReadPixels(ulong texture, int x, int y, int width, int height, bool asFloat)
        {
            var fn = s_Api.ReadPixels;
            if (!s_Ready || fn == null) return null;
            GfxStream.Flush();
            GraphicsFences.MarkSubmitted(synchronous: true);
            NativeBuffer buffer;
            if (fn(texture, x, y, width, height, asFloat ? 1 : 0, &buffer) == 0) return null;
            try
            {
                if (texture == 0 && !ScreenReadFits(buffer.Length, width, height, asFloat)) return null;
                var bytes = new byte[buffer.Length];
                new ReadOnlySpan<byte>(buffer.Data, (int)buffer.Length).CopyTo(bytes);
                return bytes;
            }
            finally
            {
                Free(buffer);
            }
        }

        /// <summary>Whether a screen read has the size asked for: a screen of another size (the
        /// window changed size since the frame began, or no frame has begun) is not read.</summary>
        internal static bool ScreenReadFits(long length, int width, int height, bool asFloat) =>
            length >= (long)Math.Max(0, width) * Math.Max(0, height) * (asFloat ? 16 : 4);

        /// <summary>A rectangle of a mip level of a texture's layer (an array slice, a cube face, a
        /// volume's depth slice) after every command so far; currentAttachment selects ReadPixels'
        /// current image instead of the retained async resolve;
        /// null without a GPU or when the texture has no such level or layer.</summary>
        internal static byte[] ReadTexture(ulong texture, int mip, int layer, int x, int y, int width, int height,
            bool asFloat, bool currentAttachment = false, bool unorm16Reciprocal = false)
        {
            var fn = s_Api.ReadTexture;
            if (!s_Ready || fn == null) return null;
            GfxStream.Flush();
            GraphicsFences.MarkSubmitted(synchronous: true);
            NativeBuffer buffer;
            int flags = (asFloat ? 1 : 0) | (currentAttachment ? 2 : 0) | (unorm16Reciprocal ? 4 : 0);
            if (fn(texture, mip, layer, x, y, width, height, flags, &buffer) == 0) return null;
            try
            {
                if (texture == 0 && !ScreenReadFits(buffer.Length, width, height, asFloat)) return null;
                var bytes = new byte[buffer.Length];
                new ReadOnlySpan<byte>(buffer.Data, (int)buffer.Length).CopyTo(bytes);
                return bytes;
            }
            finally
            {
                Free(buffer);
            }
        }

        /// <summary>A buffer's bytes after every command so far; null without a GPU.</summary>
        internal static byte[] ReadBuffer(ulong buffer, long offset, long size)
        {
            var fn = s_Api.ReadBuffer;
            if (!s_Ready || fn == null) return null;
            long started = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                GfxStream.Flush();
                GraphicsFences.MarkSubmitted(synchronous: true);
                NativeBuffer bytes;
                if (fn(buffer, offset, size, &bytes) == 0) return null;
                try
                {
                    var result = new byte[bytes.Length];
                    new ReadOnlySpan<byte>(bytes.Data, (int)bytes.Length).CopyTo(result);
                    return result;
                }
                finally
                {
                    Free(bytes);
                }
            }
            finally
            {
                if (Trace.PerfOn) Trace.Perf("native read_buffer (blocking)", started);
            }
        }

        /// <summary>A buffer's bytes from <paramref name="offset"/> on, after every command so
        /// far, into <paramref name="into"/> (as many as it holds); false without a GPU or when
        /// the buffer holds fewer. For what is read every frame: nothing is allocated here.</summary>
        internal static bool ReadBuffer(ulong buffer, long offset, Span<byte> into)
        {
            var fn = s_Api.ReadBuffer;
            if (!s_Ready || fn == null) return false;
            long started = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                GfxStream.Flush();
                GraphicsFences.MarkSubmitted(synchronous: true);
                NativeBuffer bytes;
                if (fn(buffer, offset, into.Length, &bytes) == 0) return false;
                try
                {
                    if ((long)bytes.Length < into.Length) return false;
                    new ReadOnlySpan<byte>(bytes.Data, into.Length).CopyTo(into);
                    return true;
                }
                finally
                {
                    Free(bytes);
                }
            }
            finally
            {
                if (Trace.PerfOn) Trace.Perf("native read_buffer (blocking)", started);
            }
        }

        internal static bool HasAsyncReadback =>
            s_Ready && s_Api.ReadBufferAsync != null && s_Api.ReadTextureAsync != null
            && s_Api.PollAsyncReadbacks != null && s_Api.TryTakeAsyncReadback != null
            && s_Api.WaitAsyncReadback != null && s_Api.CancelAsyncReadback != null;

        /// <summary>Enqueues a non-blocking GPU buffer readback in command order; returns a
        /// non-zero native request id, or 0 without an active GPU renderer.</summary>
        internal static ulong ReadBufferAsync(ulong buffer, long offset, long size)
        {
            var fn = s_Api.ReadBufferAsync;
            if (!s_Ready || fn == null) return 0;
            long started = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                GfxStream.Flush();
                GraphicsFences.MarkSubmitted(synchronous: false);
                return fn(buffer, offset, size);
            }
            finally
            {
                if (Trace.PerfOn) Trace.Perf("native read_buffer_async", started);
            }
        }

        /// <summary>Enqueues a non-blocking GPU texture readback in command order; returns a
        /// non-zero native request id, or 0 without an active GPU renderer.</summary>
        internal static ulong ReadTextureAsync(ulong texture, int mip, int layer, int x, int y, int width, int height,
            bool asFloat, bool currentAttachment = false, bool unorm16Reciprocal = false)
        {
            var fn = s_Api.ReadTextureAsync;
            if (!s_Ready || fn == null) return 0;
            GfxStream.Flush();
            GraphicsFences.MarkSubmitted(synchronous: false);
            int flags = (asFloat ? 1 : 0) | (currentAttachment ? 2 : 0) | (unorm16Reciprocal ? 4 : 0);
            return fn(texture, mip, layer, x, y, width, height, flags);
        }

        /// <summary>Advances pending asynchronous GPU readbacks without blocking.</summary>
        internal static void PollAsyncReadbacks()
        {
            var fn = s_Api.PollAsyncReadbacks;
            if (s_Ready && fn != null) fn();
        }

        /// <summary>Whether the active host session permits asynchronous shader compilation
        /// (true in interactive Editor GUI; false in headless/batch/probe/player runs).</summary>
        internal static bool AsyncShaderSessionAllowed()
        {
            var fn = s_Api.AsyncShaderSessionAllowed;
            return s_Ready && fn != null && fn() != 0;
        }

        /// <summary>Whether asynchronous shader compilation is currently active on the native renderer.</summary>
        internal static bool GetAsyncShaderCompilation()
        {
            var fn = s_Api.AsyncShaderCompilationGet;
            return s_Ready && fn != null && fn() != 0;
        }

        /// <summary>Updates the live user/Editor asynchronous shader compilation toggle on the native renderer.</summary>
        internal static void SetAsyncShaderCompilation(bool enabled)
        {
            var fn = s_Api.AsyncShaderCompilationSet;
            if (s_Ready && fn != null) fn(enabled ? 1 : 0);
        }

        /// <summary>Number of shader variants / graphics pipelines currently compiling in the background.</summary>
        internal static uint PendingAsyncShaderCompiles()
        {
            var fn = s_Api.AsyncShaderPendingCount;
            return s_Ready && fn != null ? fn() : 0u;
        }

        /// <summary>Updates the host's cached `(vSyncCount, targetFrameRate)` atomics without allocation.
        /// Returns <c>true</c> when the native callback was invoked.</summary>
        internal static bool SetPresentationPacing(int vSyncCount, int targetFrameRate)
        {
            var fn = s_Api.PresentationSetPacing;
            if (!s_Ready || fn == null) return false;
            fn(vSyncCount, targetFrameRate);
            return true;
        }

        /// <summary>Checks and takes a completed asynchronous GPU readback without blocking:
        /// 0 pending, 1 ready (<paramref name="bytes"/> populated), -1 error.</summary>
        internal static int TryTakeAsyncReadback(ulong id, out byte[] bytes)
        {
            bytes = null;
            var fn = s_Api.TryTakeAsyncReadback;
            if (!s_Ready || id == 0 || fn == null) return -1;
            NativeBuffer buf;
            int status = fn(id, &buf);
            if (status != 1) return status;
            try
            {
                var result = new byte[buf.Length];
                if (buf.Length > 0) new ReadOnlySpan<byte>(buf.Data, (int)buf.Length).CopyTo(result);
                bytes = result;
                return 1;
            }
            finally
            {
                Free(buf);
            }
        }

        /// <summary>Blocks until asynchronous GPU readback <paramref name="id"/> completes and
        /// returns its bytes, or null on error.</summary>
        internal static byte[] WaitAsyncReadback(ulong id)
        {
            var fn = s_Api.WaitAsyncReadback;
            if (!s_Ready || id == 0 || fn == null) return null;
            NativeBuffer buf;
            if (fn(id, &buf) == 0) return null;
            try
            {
                var result = new byte[buf.Length];
                if (buf.Length > 0) new ReadOnlySpan<byte>(buf.Data, (int)buf.Length).CopyTo(result);
                return result;
            }
            finally
            {
                Free(buf);
            }
        }

        /// <summary>Blocks until asynchronous GPU readback <paramref name="id"/> completes and
        /// copies its bytes into <paramref name="into"/> without managed array allocation.</summary>
        internal static bool WaitAsyncReadback(ulong id, Span<byte> into)
        {
            var fn = s_Api.WaitAsyncReadback;
            if (!s_Ready || id == 0 || fn == null) return false;
            NativeBuffer buf;
            if (fn(id, &buf) == 0) return false;
            try
            {
                if ((long)buf.Length < into.Length) return false;
                if (into.Length > 0) new ReadOnlySpan<byte>(buf.Data, into.Length).CopyTo(into);
                return true;
            }
            finally
            {
                Free(buf);
            }
        }

        /// <summary>Cancels and releases an unconsumed asynchronous GPU readback request.</summary>
        internal static void CancelAsyncReadback(ulong id)
        {
            var fn = s_Api.CancelAsyncReadback;
            if (s_Ready && id != 0 && fn != null) fn(id);
        }

        /// <summary>The frame's gamepad input into <paramref name="output"/> when it fits; returns its
        /// size (0 without SDL). <paramref name="family"/> is the Unity family, UTF-8.</summary>
        internal static int GamepadsState(ReadOnlySpan<byte> family, Span<byte> output)
        {
            var fn = s_Api.GamepadsState;
            if (!s_Ready || fn == null) return 0;
            fixed (byte* f = family)
            fixed (byte* o = output)
                return fn(f, family.Length, o, output.Length);
        }

        /// <summary>Applies dual-motor haptic rumble to an attached mapped SDL gamepad; returns
        /// true on success.</summary>
        internal static bool GamepadsRumble(ReadOnlySpan<byte> family, int sdlInstanceId, float low, float high)
        {
            var fn = s_Api.GamepadsRumble;
            if (!s_Ready || fn == null) return false;
            fixed (byte* f = family)
                return fn(f, family.Length, sdlInstanceId, low, high) != 0;
        }

        /// <summary>Decodes a video frame into its plane textures; false when it is not decoded (yet).
        /// Throws with the decoder's error.</summary>
        internal static bool VideoFrame(ulong decoder, long frame, ulong y, ulong u, ulong v)
        {
            var fn = s_Api.VideoFrame;
            if (!s_Ready || fn == null) throw new InvalidOperationException("the native side is not connected");
            ulong* handles = stackalloc ulong[3] { y, u, v };
            NativeBuffer error = default;
            int status = fn(decoder, frame, handles, &error);
            try
            {
                if (status < 0) throw new InvalidOperationException(error.Length == 0 ? "unknown error" : Encoding.UTF8.GetString(error.Data, (int)error.Length));
                return status > 0;
            }
            finally
            {
                Free(error);
            }
        }

        /// <summary>Pulls decoded interleaved audio frames for a VideoPlayer APIOnly stream into
        /// <paramref name="output"/> without zero-padding; returns frames written (0 when no decoded
        /// frames are available).</summary>
        internal static int VideoAudioPull(ulong stream, Span<float> output)
        {
            var fn = s_Api.VideoAudioPull;
            if (!s_Ready || stream == 0 || output.Length == 0 || fn == null) return 0;
            fixed (float* p = output)
                return fn(stream, p, output.Length);
        }

        // Resource changes take effect in order with the rendering commands: flush buffered
        // commands only when they could observe the mutated handle.

        internal static void UploadMesh(ulong handle, MeshPacket* mesh)
        {
            var fn = s_Api.UploadMesh;
            if (!s_Ready || fn == null) return;
            GfxStream.FlushForMesh(handle);
            long t0 = StageProfile.BeginTimestamp();
            fn(handle, mesh);
            if (t0 != 0L) StageProfile.AddMeshUploadTicks(System.Diagnostics.Stopwatch.GetTimestamp() - t0, deformNative: false);
        }

        internal const int MeshPacketDeformedNative = -2;
        internal const int MeshPacketParticleNative = -3;

        internal static bool HasUploadMeshDeformedNative => s_Ready && s_Api.UploadMesh != null;

        internal static void UploadMeshDeformedNative(ulong handle, ulong skinOutputId)
        {
            var fn = s_Api.UploadMesh;
            if (!s_Ready || handle == 0 || skinOutputId == 0 || fn == null) return;
            GfxStream.FlushForMesh(handle);
            var packet = new MeshPacket
            {
                VertexCount = unchecked((int)(uint)skinOutputId),
                IndexCount = unchecked((int)(uint)(skinOutputId >> 32)),
                SubmeshCount = MeshPacketDeformedNative,
            };
            long t0 = StageProfile.BeginTimestamp();
            fn(handle, &packet);
            if (t0 != 0L) StageProfile.AddMeshUploadTicks(System.Diagnostics.Stopwatch.GetTimestamp() - t0, deformNative: true);
        }

        internal static bool HasUploadParticleMeshNative => s_Ready && s_Api.UploadMesh != null;

        internal static delegate* unmanaged<void*, uint> s_TestParticleMeshBatchOverride;

        internal static bool HasBuildAndUploadParticleMeshesBatch =>
            s_TestParticleMeshBatchOverride != null
            || (s_Ready && s_Api.BuildAndUploadParticleMeshesBatch != null);

        internal static bool BuildAndUploadParticleMeshesBatch(in NativeParticleMeshBatchRequest req)
        {
            var fn = s_TestParticleMeshBatchOverride != null
                ? s_TestParticleMeshBatchOverride
                : (s_Ready ? s_Api.BuildAndUploadParticleMeshesBatch : null);
            if (fn == null) return false;
            var copy = req;
            return fn(&copy) != 0;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        internal struct NativeSpriteBatchItem
        {
            internal ulong MeshHandle;
            internal Matrix4x4 Model;
            internal Color Color;
            internal byte BakeColor;
            internal byte Mirrored;
            internal byte Pad0;
            internal byte Pad1;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        internal struct NativeSpriteBatchChunk
        {
            internal ulong MeshHandle;
            internal uint FirstItem;
            internal uint ItemCount;
            internal uint Triangles;
            internal uint Vertices;
        }

        internal static delegate* unmanaged<void*, uint, void*, uint, uint> s_TestSpriteBatchOverride;

        internal static bool HasBuildAndUploadSpriteBatch =>
            s_TestSpriteBatchOverride != null
            || (s_Ready && s_Api.BuildAndUploadSpriteBatch != null);

        internal static int BuildAndUploadSpriteBatch(ReadOnlySpan<NativeSpriteBatchItem> items, Span<NativeSpriteBatchChunk> outChunks)
        {
            var fn = s_TestSpriteBatchOverride != null
                ? s_TestSpriteBatchOverride
                : (s_Ready ? s_Api.BuildAndUploadSpriteBatch : null);
            if (fn == null || items.IsEmpty || outChunks.IsEmpty) return 0;
            fixed (NativeSpriteBatchItem* ip = items)
            fixed (NativeSpriteBatchChunk* cp = outChunks)
                return (int)fn(ip, (uint)items.Length, cp, (uint)outChunks.Length);
        }

        internal static void SpriteBatchEndFrame(bool releaseAll = false)
        {
            var fn = s_Ready ? s_Api.SpriteBatchEndFrame : null;
            if (fn != null) fn(releaseAll ? 1 : 0);
        }

        internal static void UploadParticleMeshNative(ulong handle, ulong particleBufferId)
        {
            var fn = s_Api.UploadMesh;
            if (!s_Ready || handle == 0 || particleBufferId == 0 || fn == null) return;
            GfxStream.FlushForMesh(handle);
            var packet = new MeshPacket
            {
                VertexCount = unchecked((int)(uint)particleBufferId),
                IndexCount = unchecked((int)(uint)(particleBufferId >> 32)),
                SubmeshCount = MeshPacketParticleNative,
            };
            fn(handle, &packet);
        }

        internal static bool UploadModelMesh(ulong handle, string guid, int index)
        {
            if (!s_Ready || s_Api.Call == null) return false;
            GfxStream.FlushForMesh(handle);
            var reply = Call("upload-model-mesh",
                "{\"handle\":" + handle + ",\"guid\":\"" + System.Text.Json.JsonEncodedText.Encode(guid ?? "") + "\",\"index\":" + index + "}");
            return !string.Equals(reply, "false", StringComparison.Ordinal);
        }

        internal static void ReleaseMesh(ulong handle)
        {
            var fn = s_Api.ReleaseMesh;
            if (!s_Ready || handle == 0 || fn == null) return;
            GfxStream.FlushForMesh(handle);
            fn(handle);
        }

        internal static void UploadTexture(ulong handle, TexturePacket* texture)
        {
            var fn = s_Api.UploadTexture;
            if (!s_Ready || fn == null) return;
            GfxStream.FlushForTexture(handle);
            fn(handle, texture);
        }

        /// <summary>Status returned by <see cref="ImportTextureStatus"/> when the source texture file
        /// is an unpulled Git LFS pointer stub.</summary>
        internal const int ImportTextureGitLfsPointer = 2;

        internal static int ImportTextureStatus(ulong handle, string guid, out ImportedTextureInfo info)
        {
            info = default;
            var fn = s_Api.ImportTexture;
            if (!s_Ready || fn == null) return 1;
            GfxStream.FlushForTexture(handle);
            var bytes = Encoding.UTF8.GetBytes(guid);
            fixed (byte* p = bytes)
            fixed (ImportedTextureInfo* i = &info)
                return fn(handle, p, bytes.Length, i);
        }

        internal static bool ImportTexture(ulong handle, string guid, out ImportedTextureInfo info) =>
            ImportTextureStatus(handle, guid, out info) == 0;

        /// <summary>Imports a script's RGBA8 texels (rows bottom-up) with the request's settings
        /// under its <c>generated:</c> key and uploads them to the handle; throws with the native
        /// reason when the import fails.</summary>
        internal static ImportedTextureInfo GenerateTexture(ulong handle, string request, ReadOnlySpan<byte> texels)
        {
            var fn = s_Api.GenerateTexture;
            if (!s_Ready || fn == null) throw new InvalidOperationException("the native side is not connected");
            GfxStream.FlushForTexture(handle);
            var bytes = Encoding.UTF8.GetBytes(request);
            ImportedTextureInfo info;
            NativeBuffer error = default;
            int status;
            fixed (byte* r = bytes)
            fixed (byte* t = texels)
                status = fn(handle, r, bytes.Length, t, texels.Length, &info, &error);
            try
            {
                if (status != 0)
                    throw new InvalidOperationException(error.Length == 0 ? "the texture could not be generated" : Encoding.UTF8.GetString(error.Data, (int)error.Length));
                return info;
            }
            finally { Free(error); }
        }

        internal static void ReleaseTexture(ulong handle)
        {
            var fn = s_Api.ReleaseTexture;
            if (!s_Ready || handle == 0 || fn == null) return;
            GfxStream.FlushForTexture(handle);
            fn(handle);
        }

        internal static void UpdateMaterial(ulong handle, MaterialPacket* material)
        {
            var fn = s_Api.UpdateMaterial;
            if (!s_Ready || fn == null) return;
            GfxStream.FlushForMaterial(handle);
            fn(handle, material);
        }

        internal static void ReleaseMaterial(ulong handle)
        {
            var fn = s_Api.ReleaseMaterial;
            if (!s_Ready || handle == 0 || fn == null) return;
            GfxStream.FlushForMaterial(handle);
            fn(handle);
        }

        /// <summary>A glyph of a native font face; false when the face lacks it. The coverage
        /// (top row first) is null for an empty glyph.</summary>
        internal static bool FontGlyph(ulong font, uint codepoint, float size, int style, out GlyphInfo info, out byte[] coverage)
        {
            info = default;
            coverage = null;
            var fn = s_Api.FontGlyph;
            if (!s_Ready || font == 0 || fn == null) return false;
            NativeBuffer buffer;
            GlyphInfo glyph;
            int found = fn(font, codepoint, size, style, &glyph, &buffer);
            try
            {
                info = glyph;
                if (buffer.Length > 0) coverage = new ReadOnlySpan<byte>(buffer.Data, (int)buffer.Length).ToArray();
                return found != 0;
            }
            finally
            {
                Free(buffer);
            }
        }
        /// <summary>The glyph index of a code point in a native font face; 0 when it lacks it.</summary>
        internal static uint FontGlyphIndex(ulong font, uint codepoint)
        {
            var fn = s_Api.FontGlyphIndex;
            return s_Ready && font != 0 && fn != null ? fn(font, codepoint) : 0;
        }

        /// <summary>A TextCore glyph of a native font face by index at a whole pixel size; false when
        /// the face cannot load it. Render mode 0 loads only its metrics with <paramref name="loadFlags"/>
        /// (FreeType's); a GlyphRenderMode renders it for an atlas, the pixels (top row first) null for
        /// an empty glyph; see <see cref="NativeApi.FontRenderGlyph"/>.</summary>
        internal static bool FontRenderGlyph(ulong font, uint glyph, int pixelSize, int loadFlags, int renderMode, int padding, out TextCoreGlyphInfo info, out byte[] pixels)
        {
            info = default;
            pixels = null;
            var fn = s_Api.FontRenderGlyph;
            if (!s_Ready || font == 0 || fn == null) return false;
            NativeBuffer buffer;
            TextCoreGlyphInfo rendered;
            int found = fn(font, glyph, pixelSize, loadFlags, renderMode, padding, &rendered, &buffer);
            try
            {
                info = rendered;
                if (buffer.Length > 0) pixels = new ReadOnlySpan<byte>(buffer.Data, (int)buffer.Length).ToArray();
                return found != 0;
            }
            finally
            {
                Free(buffer);
            }
        }

        /// <summary>Decodes image file bytes (PNG, JPG, TGA, ...) to RGBA8, rows bottom first.</summary>
        internal static bool DecodeImage(ReadOnlySpan<byte> bytes, out int width, out int height, out bool jpeg, out Color32[] pixels)
        {
            width = height = 0;
            jpeg = false;
            pixels = null;
            var fn = s_Api.ImageDecode;
            if (!s_Ready || bytes.Length == 0 || fn == null) return false;
            NativeBuffer buffer;
            int w, h, j, ok;
            fixed (byte* data = bytes)
                ok = fn(data, bytes.Length, &w, &h, &j, &buffer);
            try
            {
                if (ok == 0 || buffer.Length != (long)w * h * 4) return false;
                pixels = new Color32[w * h];
                new ReadOnlySpan<byte>(buffer.Data, (int)buffer.Length).CopyTo(MemoryMarshal.AsBytes(pixels.AsSpan()));
                width = w;
                height = h;
                jpeg = j != 0;
                return true;
            }
            finally
            {
                Free(buffer);
            }
        }

        /// <summary>Encodes RGBA8 (or float RGBA) pixels, rows bottom first: 0 PNG, 1 JPG, 2 TGA, 3 EXR.</summary>
        internal static byte[] EncodeImage<T>(int encoding, int quality, ReadOnlySpan<T> pixels, int width, int height) where T : unmanaged
        {
            var fn = s_Api.ImageEncode;
            if (!s_Ready || fn == null) return null;
            bool isFloat = typeof(T) == typeof(float) || typeof(T) == typeof(Color);
            NativeBuffer buffer;
            int ok;
            fixed (T* data = pixels)
                ok = fn(encoding, quality, (byte*)data, width, height, isFloat ? 1 : 0, &buffer);
            try
            {
                return ok != 0 && buffer.Length > 0 ? new ReadOnlySpan<byte>(buffer.Data, (int)buffer.Length).ToArray() : null;
            }
            finally
            {
                Free(buffer);
            }
        }

        /// <summary>The audio entries (valid once <see cref="IsReady"/>).</summary>
        internal static ref readonly NativeApi Api => ref s_Api;

        /// <summary>Latest 1-based <c>Command::EndFrame</c> sequence submitted to the render backend
        /// (0 when unavailable).</summary>
        internal static ulong GpuSubmittedFrameId()
        {
            var fn = s_Api.GpuSubmittedFrameId;
            return s_Ready && fn != null ? fn() : 0;
        }

        /// <summary>Completed Metal GPU execution duration in nanoseconds for the rendered frame
        /// with 1-based <paramref name="gpuFrameId"/>, or 0 when unavailable or incomplete.</summary>
        internal static ulong GpuFrameTimeNs(ulong gpuFrameId)
        {
            var fn = s_Api.GpuFrameTimeNs;
            return s_Ready && gpuFrameId != 0 && fn != null ? fn(gpuFrameId) : 0;
        }

        /// <summary>Highest 1-based <c>Command::SignalFence</c> sequence confirmed completed by
        /// the GPU, or 0 when unavailable or none has completed yet (lock-free, zero allocations).</summary>
        internal static ulong GraphicsFenceCompleted()
        {
            var fn = s_Api.GraphicsFenceCompleted;
            return s_Ready && fn != null ? fn() : 0;
        }

        /// <summary>Optional test override for <see cref="GpuShaderCaps"/>.</summary>
        internal static uint? GpuShaderCapsOverride;

        /// <summary>Live GPU shader-stage, MRT, MSAA, and conservative rasterization capability
        /// bitmask (bit 31: ready).</summary>
        internal static uint GpuShaderCaps()
        {
            if (GpuShaderCapsOverride is uint ov) return ov;
            var fn = s_Api.GpuShaderCaps;
            return s_Ready && fn != null ? fn() : 0;
        }
    }
}
