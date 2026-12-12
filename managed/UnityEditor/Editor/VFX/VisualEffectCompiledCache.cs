using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using Unbound.Runtime.Vfx;
using VisualEffectResource = UnityEditor.VFX.VisualEffectResource;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.VFX;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Persistent content-addressed cache for compiled <see cref="VisualEffectAsset"/> graphs under
    /// <see cref="ProjectInfo.UnboundDirectory"/> (<c>Library/Unbound/VfxCompiledCache/</c>).
    /// Stores the compiled <see cref="VisualEffectCompiledData"/>, <see cref="VisualEffectSettings"/>,
    /// shader source indices, and generated <see cref="Shader"/>/<see cref="ComputeShader"/>/<see cref="Material"/>
    /// sub-assets, keyed by strict content hashes of the <c>.vfx</c> source, <c>.meta</c>,
    /// <c>ProjectSettings/VFXManager.asset</c>, active render pipeline, build target, graphics
    /// device, color space, scripting defines, loaded game assembly hashes, and every observed asset
    /// dependency (including transitive scripted dependencies such as <c>.shadergraph</c>).
    /// </summary>
    internal static class VisualEffectCompiledCache
    {
        internal const int FormatVersion = 3;
        const uint FileMagic = 0x43584656; // "VFXC"
        const string CacheFolderName = "VfxCompiledCache";

        static readonly bool s_DisabledByEnv = Environment.GetEnvironmentVariable("UNBOUND_DISABLE_VFX_CACHE") == "1";
        internal static bool Enabled = !s_DisabledByEnv;

        internal static int Hits;
        internal static int Misses;
        internal static int Saves;
        internal static int Skips;
        internal static int CorruptRecoveries;

        static readonly HashSet<string> s_ForcedReimportGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal static Action<string> DeleteFileForTests;

        internal static void ResetStats()
        {
            Hits = 0;
            Misses = 0;
            Saves = 0;
            Skips = 0;
            CorruptRecoveries = 0;
            DeleteFileForTests = null;
            s_ForcedReimportGuids.Clear();
        }

        enum ValueKind : byte
        {
            Int = 1,
            UInt = 2,
            Float = 3,
            Vector2 = 4,
            Vector3 = 5,
            Vector4 = 6,
            Matrix4x4 = 7,
            Bool = 8,
            Curve = 9,
            Gradient = 10,
            TextureValue = 11,
            TextureObject = 12,
            MeshValue = 13,
            MeshObject = 14,
            NullSkinnedMesh = 15,
            NullGraphicsBuffer = 16,
        }

        enum ObjRefKind : byte
        {
            Null = 0,
            ExternalAsset = 1,
            DefaultTexture = 2,
        }

        internal static string CacheFilePath(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath) && string.IsNullOrEmpty(ProjectInfo.UnboundDirectoryPath))
                return null;
            var clean = guid.ToLowerInvariant();
            var prefix = clean.Length >= 2 ? clean.Substring(0, 2) : "00";
            return ProjectInfo.UnboundPath(CacheFolderName, "v" + FormatVersion, prefix,
                $"{clean}_{(int)EditorUserBuildSettingsInfo.ActiveBuildTarget}.bin");
        }

        internal static bool Invalidate(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return true;
            var path = CacheFilePath(guid);
            if (string.IsNullOrEmpty(path))
            {
                s_ForcedReimportGuids.Remove(guid);
                return true;
            }
            try
            {
                if (File.Exists(path))
                {
                    if (DeleteFileForTests != null) DeleteFileForTests(path);
                    else File.Delete(path);
                }
            }
            catch (Exception) { }
            if (!File.Exists(path))
            {
                s_ForcedReimportGuids.Remove(guid);
                return true;
            }
            s_ForcedReimportGuids.Add(guid);
            return false;
        }

        internal static void InvalidateForReimport(string guid) => Invalidate(guid);

        internal static string ComputeCompositeKey(
            AssetDatabaseRuntime.AssetInfo info,
            Dictionary<string, string> hashMemo,
            int payloadVersion = ScriptedArtifactObjectCodec.PayloadVersion)
        {
            var sb = new StringBuilder(512);
            sb.Append("v=").Append(FormatVersion)
              .Append("|rt=").Append(VisualEffectAsset.RuntimeDataVersion)
              .Append("|codec=").Append(payloadVersion).Append('\n');
            if (!ScriptedImporterArtifactCache.AppendEnvironmentKey(sb, hashMemo)) return null;
            if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                var vfxMgr = Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings", "VFXManager.asset");
                var vfxMgrHash = ScriptedImporterArtifactCache.HashFile(vfxMgr, hashMemo);
                if (ScriptedImporterArtifactCache.IsUnreadable(vfxMgrHash)) return null;
                sb.Append("vfxmgr=").Append(vfxMgrHash).Append('\n');
            }
            sb.Append("asset=").Append(info.Guid).Append('|').Append(info.Path).Append('\n');
            var srcHash = ScriptedImporterArtifactCache.HashFile(info.File, hashMemo);
            var metaHash = ScriptedImporterArtifactCache.HashFile(string.IsNullOrEmpty(info.File) ? null : info.File + ".meta", hashMemo);
            if (ScriptedImporterArtifactCache.IsUnreadable(srcHash) || ScriptedImporterArtifactCache.IsUnreadable(metaHash)) return null;
            sb.Append("src=").Append(srcHash).Append('\n');
            sb.Append("meta=").Append(metaHash).Append('\n');
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
        }

        internal static bool TryLoad(AssetDatabaseRuntime.AssetInfo info, out LoadedFile file)
        {
            file = null;
            if (!Enabled || info == null
                || string.IsNullOrEmpty(info.Guid) || string.IsNullOrEmpty(info.File))
                return false;
            if (!info.Path.EndsWith(VisualEffectResource.Extension, StringComparison.OrdinalIgnoreCase))
                return false;
            if (VisualEffectResource.onCompileResource == null)
                return false;
            if (s_ForcedReimportGuids.Contains(info.Guid))
            {
                Misses++;
                return false;
            }

            var cachePath = CacheFilePath(info.Guid);
            if (string.IsNullOrEmpty(cachePath) || !File.Exists(cachePath))
            {
                Misses++;
                return false;
            }

            long perfStart = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            var hashMemo = new Dictionary<string, string>(StringComparer.Ordinal);
            var validatedStamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool corrupt = false;
            LoadedFile importedFile = null;
            VisualEffectAsset main = null;
            try
            {
                using var fs = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
                using var br = new BinaryReader(fs, Encoding.UTF8);
                if (fs.Length < 16 || br.ReadUInt32() != FileMagic || br.ReadInt32() != FormatVersion)
                {
                    corrupt = true;
                    goto Fail;
                }
                string storedKey = br.ReadString();
                string expectedKey = ComputeCompositeKey(info, hashMemo);
                if (string.IsNullOrEmpty(expectedKey) || !string.Equals(storedKey, expectedKey, StringComparison.Ordinal))
                    goto Fail;

                // Validate observed dependencies.
                int depCount = ScriptedArtifactObjectCodec.ReadCheckedCount(br, 7, 50000);
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { info.Guid };
                for (int i = 0; i < depCount; i++)
                {
                    string depGuid = br.ReadString();
                    string depPath = br.ReadString();
                    bool expectedExists = br.ReadBoolean();
                    string expectedHash = br.ReadString();
                    string expectedMetaHash = br.ReadString();
                    bool isScripted = br.ReadBoolean();
                    string depStamp = br.ReadString();

                    if (!ScriptedImporterArtifactCache.ValidateArtifactDep(
                            depGuid, depPath, expectedExists, expectedHash, expectedMetaHash,
                            isScripted, depStamp, hashMemo, validatedStamps, visited))
                        goto Fail;
                }

                // Read imported sub-objects blob (Shaders, ComputeShaders, Materials, and any externalProcessor ScriptableObjects).
                int importedBlobLen = br.ReadInt32();
                if (importedBlobLen < 0 || importedBlobLen > fs.Length - fs.Position) { corrupt = true; goto Fail; }
                var importedBlob = br.ReadBytes(importedBlobLen);
                if (!ScriptedArtifactObjectCodec.TryDeserialize(importedBlob, info.Path, info.Guid, out importedFile, out var err))
                {
                    corrupt = true;
                    if (Trace.PerfOn && Native.IsReady)
                        Native.Log(3, $"[trace] vfx-cache: deserialize imported objects failed for {info.Path}: {err}");
                    goto Fail;
                }

                int importedIdCount = ScriptedArtifactObjectCodec.ReadCheckedCount(br, 8, 50000);
                var importedObjects = new List<Object>(importedIdCount);
                for (int i = 0; i < importedIdCount; i++)
                {
                    long fid = br.ReadInt64();
                    if (!importedFile.Objects.TryGetValue(fid, out var obj) || obj == null)
                    {
                        corrupt = true;
                        goto Fail;
                    }
                    importedObjects.Add(obj);
                }

                var settings = ReadSettings(br);
                var data = ReadCompiledData(br, importedFile.Objects, out var shaderSourceIndices, out bool dataOk);
                if (!dataOk)
                {
                    corrupt = true;
                    goto Fail;
                }

                // Build final LoadedFile containing VisualEffectAsset + its imported sub-assets (Shaders/ComputeShaders/Materials).
                using (ObjectRegistry.AsAssets())
                {
                    main = VisualEffectAsset.Create();
                    main.m_Name = Path.GetFileNameWithoutExtension(info.Path);
                    main.IsPersistentAsset = true;
                }
                data.Seal();
                main.m_Settings = settings;
                main.m_Data = data;
                main.m_ShaderSourceIndices = shaderSourceIndices;
                main.m_Imported = importedObjects.ToArray();

                var result = new LoadedFile { Guid = info.Guid, Path = info.Path, MainObject = main };
                result.Objects[VisualEffectImports.AssetFileId] = main;
                var importedSet = new HashSet<Object>(importedObjects, ReferenceEqualityComparer.Instance);
                foreach (var kv in importedFile.Objects)
                {
                    if (kv.Value != null && importedSet.Contains(kv.Value))
                    {
                        result.Objects[kv.Key] = kv.Value;
                        EditorUtility.ClearDirty(kv.Value);
                    }
                }

                Hits++;
                if (perfStart != 0) Trace.Perf("vfx-cache hit", perfStart);
                file = result;
                return true;
            }
            catch (Exception e) when (e is EndOfStreamException || e is InvalidDataException || e is FormatException
                || e is ArgumentOutOfRangeException || e is OverflowException)
            {
                corrupt = true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // Non-corrupt I/O error: fall through to miss.
            }

        Fail:
            if (main != null)
            {
                try { Object.DestroyImmediate(main, true); }
                catch (Exception) { }
            }
            if (importedFile != null)
                DestroyObjects(importedFile.Objects.Values);
            if (corrupt)
            {
                CorruptRecoveries++;
                try { if (File.Exists(cachePath)) File.Delete(cachePath); }
                catch (Exception) { }
            }
            Misses++;
            if (perfStart != 0) Trace.Perf("vfx-cache miss", perfStart);
            return false;
        }

        internal static void TrySave(
            AssetDatabaseRuntime.AssetInfo info,
            VisualEffectResource resource,
            VisualEffectAsset asset,
            LoadedFile file,
            ScriptedImporterArtifactCache.DependencyRecorder recorded)
        {
            if (!Enabled || info == null || resource == null || asset == null || file == null || recorded == null)
                return;
            if (!info.Path.EndsWith(VisualEffectResource.Extension, StringComparison.OrdinalIgnoreCase))
                return;
            if (VisualEffectResource.onCompileResource == null)
                return;
            // Do not cache unsaved in-memory edits (and leave on-disk cache untouched for unsaved edits).
            if (EditorUtility.IsDirty(resource))
            {
                Skips++;
                return;
            }
            if (resource.m_Contents != null)
            {
                foreach (var c in resource.m_Contents)
                    if (c != null && EditorUtility.IsDirty(c)) { Skips++; return; }
            }

            var cachePath = CacheFilePath(info.Guid);
            if (string.IsNullOrEmpty(cachePath)) return;

            var data = asset.m_Data;
            if (data == null || data.CompiledVersion == 0)
            {
                Invalidate(info.Guid);
                Skips++;
                return;
            }

            // Collect all objects to serialize via ScriptedArtifactObjectCodec:
            // asset.m_Imported (Shaders, ComputeShaders, Materials) plus any externalProcessor ScriptableObjects.
            var subFile = new LoadedFile { Guid = info.Guid, Path = info.Path };
            var objToId = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            foreach (var kv in file.Objects)
                if (kv.Value != null) objToId[kv.Value] = kv.Key;

            var importedIds = new List<long>(asset.m_Imported?.Length ?? 0);
            var usedIds = new HashSet<long>();
            if (asset.m_Imported != null)
            {
                foreach (var o in asset.m_Imported)
                {
                    if (o == null || !objToId.TryGetValue(o, out long fid))
                    {
                        Invalidate(info.Guid);
                        Skips++;
                        return;
                    }
                    subFile.Objects[fid] = o;
                    importedIds.Add(fid);
                    usedIds.Add(fid);
                }
            }

            // Include any non-imported externalProcessor objects (e.g. VFXSpawnerCallbacks) under synthetic IDs.
            long nextExtProcId = -500000L;
            var procToId = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            foreach (var kv in subFile.Objects) procToId[kv.Value] = kv.Key;
            if (data.Processors != null)
            {
                for (int s = 0; s < data.Processors.Length; s++)
                {
                    var row = data.Processors[s];
                    if (row == null) continue;
                    for (int t = 0; t < row.Length; t++)
                    {
                        var proc = row[t];
                        if (proc == null || procToId.ContainsKey(proc)) continue;
                        if (proc is ScriptableObject)
                        {
                            while (usedIds.Contains(nextExtProcId)) nextExtProcId--;
                            long sid = nextExtProcId--;
                            usedIds.Add(sid);
                            subFile.Objects[sid] = proc;
                            procToId[proc] = sid;
                        }
                        else
                        {
                            Invalidate(info.Guid);
                            Skips++;
                            return;
                        }
                    }
                }
            }

            if (!ScriptedArtifactObjectCodec.TrySerialize(subFile, info.Path, info.Guid, out var importedBlob, out var codecExternalGuids, out var skipReason))
            {
                Invalidate(info.Guid);
                Skips++;
                if (Trace.PerfOn && Native.IsReady)
                    Native.Log(3, $"[trace] vfx-cache: skip '{info.Path}': {skipReason}");
                return;
            }

            var valueExternalGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Pre-serialize compiled data into memory first so any unsupported value container skips cleanly.
            byte[] compiledBytes;
            using (var cms = new MemoryStream(4096))
            using (var cw = new BinaryWriter(cms, Encoding.UTF8, leaveOpen: true))
            {
                WriteSettings(cw, asset.m_Settings);
                if (!TryWriteCompiledData(cw, data, asset.m_ShaderSourceIndices, procToId, info.Guid, valueExternalGuids, out var dataSkip))
                {
                    Invalidate(info.Guid);
                    Skips++;
                    if (Trace.PerfOn && Native.IsReady)
                        Native.Log(3, $"[trace] vfx-cache: skip data '{info.Path}': {dataSkip}");
                    return;
                }
                cw.Flush();
                compiledBytes = cms.ToArray();
            }

            // Build dependency list from all observed assets, codec external refs, and value external refs,
            // expanding any already-loaded VFX subgraphs (.vfxoperator / .vfxblock) transitively.
            var hashMemo = new Dictionary<string, string>(StringComparer.Ordinal);
            var validatedStamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var seedGuids = new HashSet<string>(recorded.ArtifactGuids, StringComparer.OrdinalIgnoreCase);
            if (codecExternalGuids != null)
                foreach (var g in codecExternalGuids) seedGuids.Add(g);
            foreach (var g in valueExternalGuids) seedGuids.Add(g);
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            VisualEffectImports.CollectTransitiveSubgraphDeps(seedGuids, expanded);
            var depGuids = new List<string>(expanded);
            depGuids.Sort(StringComparer.OrdinalIgnoreCase);
            var deps = new List<(string Guid, string Path, bool Exists, string FileHash, string MetaHash, bool IsScripted, string DepStamp)>();
            foreach (var depGuid in depGuids)
            {
                if (string.Equals(depGuid, info.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                var phys = ScriptedImporterArtifactCache.ResolvePhysicalFileByGuid(depGuid, out var depPath);
                bool exists = !string.IsNullOrEmpty(phys) && File.Exists(phys);
                string fh = exists ? ScriptedImporterArtifactCache.HashFile(phys, hashMemo) : "";
                string mh = exists ? ScriptedImporterArtifactCache.HashFile(phys + ".meta", hashMemo) : "";
                if (ScriptedImporterArtifactCache.IsUnreadable(fh) || ScriptedImporterArtifactCache.IsUnreadable(mh))
                {
                    Invalidate(info.Guid);
                    Skips++;
                    return;
                }
                bool isScripted = false;
                string depStamp = "";
                if (exists && ScriptedImporterArtifactCache.TryGetScriptedDepStamp(depGuid, hashMemo, validatedStamps, out bool depIsScr, out var st))
                {
                    isScripted = depIsScr;
                    if (isScripted)
                    {
                        if (string.IsNullOrEmpty(st))
                        {
                            Invalidate(info.Guid);
                            Skips++;
                            return;
                        }
                        depStamp = st;
                    }
                }
                deps.Add((depGuid, depPath ?? "", exists, fh, mh, isScripted, depStamp));
            }

            var compositeKey = ComputeCompositeKey(info, hashMemo);
            if (string.IsNullOrEmpty(compositeKey))
            {
                Invalidate(info.Guid);
                Skips++;
                return;
            }
            string temp = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
                temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var bw = new BinaryWriter(fs, Encoding.UTF8))
                {
                    bw.Write(FileMagic);
                    bw.Write(FormatVersion);
                    bw.Write(compositeKey);
                    bw.Write(deps.Count);
                    foreach (var d in deps)
                    {
                        bw.Write(d.Guid);
                        bw.Write(d.Path);
                        bw.Write(d.Exists);
                        bw.Write(d.FileHash);
                        bw.Write(d.MetaHash);
                        bw.Write(d.IsScripted);
                        bw.Write(d.DepStamp);
                    }
                    bw.Write(importedBlob.Length);
                    bw.Write(importedBlob);
                    bw.Write(importedIds.Count);
                    foreach (var fid in importedIds) bw.Write(fid);
                    bw.Write(compiledBytes);
                }
                File.Move(temp, cachePath, overwrite: true);
                temp = null;
                s_ForcedReimportGuids.Remove(info.Guid);
                Saves++;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                if (temp != null)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception) { }
                }
                if (Trace.PerfOn && Native.IsReady)
                    Native.Log(3, $"[trace] vfx-cache: write failed '{info.Path}': {e.Message}");
            }
        }

        // ------------------------------------------------------------------ Serialization helpers

        static void DestroyObjects(IEnumerable<Object> objects)
        {
            foreach (var o in objects)
                if (o != null) try { Object.DestroyImmediate(o, true); } catch (Exception) { }
        }

        static void WriteSettings(BinaryWriter w, VisualEffectSettings s)
        {
            w.Write((int)s.Renderer.motionVectorGenerationMode);
            w.Write((int)s.Renderer.shadowCastingMode);
            w.Write((int)s.Renderer.rayTracingMode);
            w.Write(s.Renderer.receiveShadows);
            w.Write((int)s.Renderer.reflectionProbeUsage);
            w.Write((int)s.Renderer.lightProbeUsage);
            w.Write((int)s.CullingFlags);
            w.Write((int)s.UpdateMode);
            w.Write(s.PreWarmDeltaTime);
            w.Write(s.PreWarmStepCount);
            w.Write(s.InitialEventName ?? "");
            w.Write((int)s.InstancingMode);
            w.Write(s.InstancingCapacity);
        }

        static VisualEffectSettings ReadSettings(BinaryReader r) => new VisualEffectSettings
        {
            Renderer = new VFXRendererSettings
            {
                motionVectorGenerationMode = (MotionVectorGenerationMode)r.ReadInt32(),
                shadowCastingMode = (ShadowCastingMode)r.ReadInt32(),
                rayTracingMode = (RayTracingAccelerationStructure.RayTracingModeMask)r.ReadInt32(),
                receiveShadows = r.ReadBoolean(),
                reflectionProbeUsage = (ReflectionProbeUsage)r.ReadInt32(),
                lightProbeUsage = (LightProbeUsage)r.ReadInt32(),
            },
            CullingFlags = (VFXCullingFlags)r.ReadInt32(),
            UpdateMode = (VFXUpdateMode)r.ReadInt32(),
            PreWarmDeltaTime = r.ReadSingle(),
            PreWarmStepCount = r.ReadUInt32(),
            InitialEventName = r.ReadString(),
            InstancingMode = (VFXInstancingMode)r.ReadInt32(),
            InstancingCapacity = r.ReadUInt32(),
        };

        static bool TryWriteCompiledData(
            BinaryWriter w,
            VisualEffectCompiledData d,
            int[][] sourceIndices,
            Dictionary<Object, long> procToId,
            string selfGuid,
            HashSet<string> externalGuids,
            out string skipReason)
        {
            skipReason = null;
            w.Write((int)d.ShadowCastingMode);
            w.Write((int)d.MotionVectorGenerationMode);
            w.Write((int)d.InstancingDisabledReason);
            w.Write(d.CompiledVersion);

            WriteExpressions(w, d.Expressions);
            WriteExpressions(w, d.ExpressionsPerSpawnEventAttribute);

            var values = d.Values ?? Array.Empty<VFXExpressionValueContainerDesc>();
            w.Write(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                if (!TryWriteValueContainer(w, values[i], selfGuid, externalGuids, out skipReason))
                    return false;
            }

            var exposed = d.Exposed ?? Array.Empty<VFXExposedMapping>();
            w.Write(exposed.Length);
            foreach (var e in exposed)
            {
                w.Write(e.mapping.name ?? "");
                w.Write(e.mapping.index);
                w.Write((int)e.space);
            }

            var systems = d.Systems ?? Array.Empty<VFXEditorSystemDesc>();
            w.Write(systems.Length);
            for (int s = 0; s < systems.Length; s++)
            {
                var sys = systems[s];
                w.Write((int)sys.type);
                w.Write((int)sys.flags);
                w.Write(sys.capacity);
                w.Write(sys.layer);
                w.Write(sys.name ?? "");
                WriteMappings(w, sys.buffers);
                WriteMappings(w, sys.values);
                var splits = sys.instanceSplitDescs ?? Array.Empty<VFXInstanceSplitDesc>();
                w.Write(splits.Length);
                foreach (var sp in splits) WriteUIntArray(w, sp.values);

                var tasks = sys.tasks ?? Array.Empty<VFXEditorTaskDesc>();
                w.Write(tasks.Length);
                for (int t = 0; t < tasks.Length; t++)
                {
                    var task = tasks[t];
                    w.Write((int)task.type);
                    WriteMappings(w, task.buffers);
                    var tempBufs = task.temporaryBuffers ?? Array.Empty<VFXMappingTemporary>();
                    w.Write(tempBufs.Length);
                    foreach (var tb in tempBufs)
                    {
                        w.Write(tb.mapping.name ?? "");
                        w.Write(tb.mapping.index);
                        w.Write(tb.pastFrameIndex);
                        w.Write(tb.perCameraBuffer);
                    }
                    WriteMappings(w, task.values);
                    WriteMappings(w, task.parameters);
                    w.Write(task.instanceSplitIndex);
                    w.Write(task.usesMaterialVariant);
                    int srcIdx = sourceIndices != null && s < sourceIndices.Length && t < sourceIndices[s].Length ? sourceIndices[s][t] : -1;
                    w.Write(srcIdx);
                    var proc = d.Processors != null && s < d.Processors.Length && t < d.Processors[s].Length ? d.Processors[s][t] : null;
                    if (proc == null)
                    {
                        w.Write((byte)0);
                    }
                    else if (procToId.TryGetValue(proc, out long fid))
                    {
                        w.Write((byte)1);
                        w.Write(fid);
                    }
                    else
                    {
                        skipReason = $"untracked task processor {proc.GetType().FullName}";
                        return false;
                    }
                    string refusal = d.OutputRefusals != null && s < d.OutputRefusals.Length && t < d.OutputRefusals[s].Length
                        ? d.OutputRefusals[s][t] : null;
                    w.Write(refusal != null);
                    if (refusal != null) w.Write(refusal);
                }
            }

            var events = d.Events ?? Array.Empty<VFXEventDesc>();
            w.Write(events.Length);
            foreach (var ev in events)
            {
                w.Write(ev.name ?? "");
                WriteUIntArray(w, ev.startSystems);
                WriteUIntArray(w, ev.stopSystems);
                WriteUIntArray(w, ev.initSystems);
            }

            var gpuBufs = d.GpuBuffers ?? Array.Empty<VFXGPUBufferDesc>();
            w.Write(gpuBufs.Length);
            foreach (var gb in gpuBufs) WriteGpuBuffer(w, gb);

            var cpuBufs = d.CpuBuffers ?? Array.Empty<VFXCPUBufferDesc>();
            w.Write(cpuBufs.Length);
            foreach (var cb in cpuBufs)
            {
                WriteLayout(w, cb.layout);
                w.Write(cb.capacity);
                w.Write(cb.stride);
            }

            var cpuWords = d.CpuInitialWords ?? Array.Empty<uint[]>();
            w.Write(cpuWords.Length);
            foreach (var row in cpuWords) WriteUIntArray(w, row);

            var tmpBufs = d.TemporaryBuffers ?? Array.Empty<VFXTemporaryGPUBufferDesc>();
            w.Write(tmpBufs.Length);
            foreach (var tb in tmpBufs)
            {
                WriteGpuBuffer(w, tb.desc);
                w.Write(tb.frameCount);
            }
            return true;
        }

        static VisualEffectCompiledData ReadCompiledData(
            BinaryReader r,
            Dictionary<long, Object> importedObjects,
            out int[][] sourceIndices,
            out bool ok)
        {
            ok = false;
            sourceIndices = Array.Empty<int[]>();
            var d = new VisualEffectCompiledData
            {
                ShadowCastingMode = (ShadowCastingMode)r.ReadInt32(),
                MotionVectorGenerationMode = (MotionVectorGenerationMode)r.ReadInt32(),
                InstancingDisabledReason = (VFXInstancingDisabledReason)r.ReadInt32(),
                CompiledVersion = r.ReadUInt32(),
                Expressions = ReadExpressions(r),
                ExpressionsPerSpawnEventAttribute = ReadExpressions(r),
            };

            int valCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 5);
            d.Values = new VFXExpressionValueContainerDesc[valCount];
            for (int i = 0; i < valCount; i++)
            {
                d.Values[i] = ReadValueContainer(r, out bool vOk);
                if (!vOk) return null;
            }

            int expCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 9);
            d.Exposed = new VFXExposedMapping[expCount];
            for (int i = 0; i < expCount; i++)
            {
                d.Exposed[i] = new VFXExposedMapping
                {
                    mapping = new VFXMapping(r.ReadString(), r.ReadInt32()),
                    space = (VFXSpace)r.ReadInt32(),
                };
            }

            int sysCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 32);
            d.Systems = new VFXEditorSystemDesc[sysCount];
            d.Processors = new Object[sysCount][];
            d.OutputRefusals = new string[sysCount][];
            sourceIndices = new int[sysCount][];
            for (int s = 0; s < sysCount; s++)
            {
                var sys = new VFXEditorSystemDesc
                {
                    type = (VFXSystemType)r.ReadInt32(),
                    flags = (VFXSystemFlag)r.ReadInt32(),
                    capacity = r.ReadUInt32(),
                    layer = r.ReadUInt32(),
                    name = r.ReadString(),
                    buffers = ReadMappings(r),
                    values = ReadMappings(r),
                };
                int splitCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 4);
                sys.instanceSplitDescs = new VFXInstanceSplitDesc[splitCount];
                for (int i = 0; i < splitCount; i++)
                    sys.instanceSplitDescs[i] = new VFXInstanceSplitDesc { values = ReadUIntArray(r) };

                int taskCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 24);
                sys.tasks = new VFXEditorTaskDesc[taskCount];
                d.Processors[s] = new Object[taskCount];
                d.OutputRefusals[s] = new string[taskCount];
                sourceIndices[s] = new int[taskCount];
                for (int t = 0; t < taskCount; t++)
                {
                    var task = new VFXEditorTaskDesc
                    {
                        type = (VFXTaskType)r.ReadInt32(),
                        buffers = ReadMappings(r),
                    };
                    int tbCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 10);
                    task.temporaryBuffers = new VFXMappingTemporary[tbCount];
                    for (int i = 0; i < tbCount; i++)
                        task.temporaryBuffers[i] = new VFXMappingTemporary(new VFXMapping(r.ReadString(), r.ReadInt32()), r.ReadUInt32(), r.ReadBoolean());
                    task.values = ReadMappings(r);
                    task.parameters = ReadMappings(r);
                    task.instanceSplitIndex = r.ReadUInt32();
                    task.usesMaterialVariant = r.ReadBoolean();
                    int srcIdx = r.ReadInt32();
                    sourceIndices[s][t] = srcIdx;
                    byte procMode = r.ReadByte();
                    Object proc = null;
                    if (procMode == 1)
                    {
                        long fid = r.ReadInt64();
                        if (!importedObjects.TryGetValue(fid, out proc)) return null;
                    }
                    else if (procMode != 0) return null;
                    if (srcIdx >= 0) task.shaderSourceIndex = srcIdx;
                    else task.externalProcessor = proc;
                    d.Processors[s][t] = proc;
                    bool hasRefusal = r.ReadBoolean();
                    d.OutputRefusals[s][t] = hasRefusal ? r.ReadString() : null;
                    sys.tasks[t] = task;
                }
                d.Systems[s] = sys;
            }

            int evCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 13);
            d.Events = new VFXEventDesc[evCount];
            for (int i = 0; i < evCount; i++)
            {
                d.Events[i] = new VFXEventDesc
                {
                    name = r.ReadString(),
                    startSystems = ReadUIntArray(r),
                    stopSystems = ReadUIntArray(r),
                    initSystems = ReadUIntArray(r),
                };
            }

            int gpuCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 24);
            d.GpuBuffers = new VFXGPUBufferDesc[gpuCount];
            for (int i = 0; i < gpuCount; i++) d.GpuBuffers[i] = ReadGpuBuffer(r);

            int cpuCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 12);
            d.CpuBuffers = new VFXCPUBufferDesc[cpuCount];
            for (int i = 0; i < cpuCount; i++)
            {
                d.CpuBuffers[i] = new VFXCPUBufferDesc
                {
                    layout = ReadLayout(r),
                    capacity = r.ReadUInt32(),
                    stride = r.ReadUInt32(),
                };
            }

            int cwCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 4);
            d.CpuInitialWords = new uint[cwCount][];
            for (int i = 0; i < cwCount; i++) d.CpuInitialWords[i] = ReadUIntArray(r);

            int tmpCount = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 28);
            d.TemporaryBuffers = new VFXTemporaryGPUBufferDesc[tmpCount];
            for (int i = 0; i < tmpCount; i++)
            {
                d.TemporaryBuffers[i] = new VFXTemporaryGPUBufferDesc
                {
                    desc = ReadGpuBuffer(r),
                    frameCount = r.ReadUInt32(),
                };
            }

            ok = true;
            return d;
        }

        static bool TryWriteValueContainer(BinaryWriter w, VFXExpressionValueContainerDesc entry, string selfGuid, HashSet<string> externalGuids, out string skipReason)
        {
            skipReason = null;
            if (entry == null) { skipReason = "null value container"; return false; }
            switch (entry)
            {
                case VFXExpressionValueContainerDesc<int> v:
                    w.Write((byte)ValueKind.Int); w.Write(v.expressionIndex); w.Write(v.value); return true;
                case VFXExpressionValueContainerDesc<uint> v:
                    w.Write((byte)ValueKind.UInt); w.Write(v.expressionIndex); w.Write(v.value); return true;
                case VFXExpressionValueContainerDesc<float> v:
                    w.Write((byte)ValueKind.Float); w.Write(v.expressionIndex); w.Write(v.value); return true;
                case VFXExpressionValueContainerDesc<Vector2> v:
                    w.Write((byte)ValueKind.Vector2); w.Write(v.expressionIndex); w.Write(v.value.x); w.Write(v.value.y); return true;
                case VFXExpressionValueContainerDesc<Vector3> v:
                    w.Write((byte)ValueKind.Vector3); w.Write(v.expressionIndex); w.Write(v.value.x); w.Write(v.value.y); w.Write(v.value.z); return true;
                case VFXExpressionValueContainerDesc<Vector4> v:
                    w.Write((byte)ValueKind.Vector4); w.Write(v.expressionIndex); w.Write(v.value.x); w.Write(v.value.y); w.Write(v.value.z); w.Write(v.value.w); return true;
                case VFXExpressionValueContainerDesc<Matrix4x4> v:
                    w.Write((byte)ValueKind.Matrix4x4); w.Write(v.expressionIndex);
                    for (int i = 0; i < 16; i++) w.Write(v.value[i]);
                    return true;
                case VFXExpressionValueContainerDesc<bool> v:
                    w.Write((byte)ValueKind.Bool); w.Write(v.expressionIndex); w.Write(v.value); return true;
                case VFXExpressionValueContainerDesc<AnimationCurve> v:
                {
                    w.Write((byte)ValueKind.Curve); w.Write(v.expressionIndex);
                    var c = v.value;
                    w.Write(c != null);
                    if (c != null)
                    {
                        w.Write((int)c.preWrapMode);
                        w.Write((int)c.postWrapMode);
                        var keys = c.keys ?? Array.Empty<Keyframe>();
                        w.Write(keys.Length);
                        foreach (var k in keys)
                        {
                            w.Write(k.time); w.Write(k.value); w.Write(k.inTangent); w.Write(k.outTangent);
                            w.Write(k.inWeight); w.Write(k.outWeight); w.Write((int)k.weightedMode);
                        }
                    }
                    return true;
                }
                case VFXExpressionValueContainerDesc<Gradient> v:
                {
                    w.Write((byte)ValueKind.Gradient); w.Write(v.expressionIndex);
                    var g = v.value;
                    w.Write(g != null);
                    if (g != null)
                    {
                        w.Write((int)g.mode);
                        w.Write((int)g.colorSpace);
                        var ck = g.colorKeys ?? Array.Empty<GradientColorKey>();
                        w.Write(ck.Length);
                        foreach (var k in ck) { w.Write(k.color.r); w.Write(k.color.g); w.Write(k.color.b); w.Write(k.color.a); w.Write(k.time); }
                        var ak = g.alphaKeys ?? Array.Empty<GradientAlphaKey>();
                        w.Write(ak.Length);
                        foreach (var k in ak) { w.Write(k.alpha); w.Write(k.time); }
                    }
                    return true;
                }
                case VFXExpressionValueContainerDesc<Texture> v:
                    w.Write((byte)ValueKind.TextureValue); w.Write(v.expressionIndex);
                    return TryWriteExternalObjectRef(w, v.value, selfGuid, externalGuids, out skipReason);
                case VFXExpressionObjectValueContainerDesc<Texture> v:
                    w.Write((byte)ValueKind.TextureObject); w.Write(v.expressionIndex);
                    return TryWriteExternalObjectRef(w, v.instanceID != 0 ? ObjectRegistry.FindById(v.instanceID) : null, selfGuid, externalGuids, out skipReason);
                case VFXExpressionValueContainerDesc<Mesh> v:
                    w.Write((byte)ValueKind.MeshValue); w.Write(v.expressionIndex);
                    return TryWriteExternalObjectRef(w, v.value, selfGuid, externalGuids, out skipReason);
                case VFXExpressionObjectValueContainerDesc<Mesh> v:
                    w.Write((byte)ValueKind.MeshObject); w.Write(v.expressionIndex);
                    return TryWriteExternalObjectRef(w, v.instanceID != 0 ? ObjectRegistry.FindById(v.instanceID) : null, selfGuid, externalGuids, out skipReason);
                case VFXExpressionObjectValueContainerDesc<SkinnedMeshRenderer> v:
                    if (v.instanceID != 0) { skipReason = "non-null SkinnedMeshRenderer value"; return false; }
                    w.Write((byte)ValueKind.NullSkinnedMesh); w.Write(v.expressionIndex); return true;
                case VFXExpressionValueContainerDesc<GraphicsBuffer> v:
                    if (v.value != null) { skipReason = "non-null GraphicsBuffer value"; return false; }
                    w.Write((byte)ValueKind.NullGraphicsBuffer); w.Write(v.expressionIndex); return true;
                default:
                    skipReason = $"unsupported VFX value container {entry.GetType().FullName}";
                    return false;
            }
        }

        static bool TryWriteExternalObjectRef(BinaryWriter w, Object obj, string selfGuid, HashSet<string> externalGuids, out string skipReason)
        {
            skipReason = null;
            if (obj == null) { w.Write((byte)ObjRefKind.Null); return true; }
            if (AssetDatabaseRuntime.TryGetLocation(obj, out var guid, out var fileId)
                && !string.Equals(guid, selfGuid, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(guid) && !UnityYamlWriter.Writer.IsBuiltinGuid(guid))
                    externalGuids?.Add(guid.ToLowerInvariant());
                w.Write((byte)ObjRefKind.ExternalAsset);
                w.Write(guid);
                w.Write(fileId);
                return true;
            }
            if (obj is Texture t && ScriptedArtifactObjectCodec.DefaultTextureName(t) is { } defName)
            {
                w.Write((byte)ObjRefKind.DefaultTexture);
                w.Write(defName);
                return true;
            }
            skipReason = $"unlocatable VFX object value {obj.GetType().FullName} '{obj.name}'";
            return false;
        }

        static Object ReadExternalObjectRef(BinaryReader r, Type expected, out bool ok)
        {
            ok = true;
            var kind = (ObjRefKind)r.ReadByte();
            switch (kind)
            {
                case ObjRefKind.Null: return null;
                case ObjRefKind.ExternalAsset:
                {
                    string guid = r.ReadString();
                    long fileId = r.ReadInt64();
                    return AssetDatabaseRuntime.Load(guid, fileId, expected);
                }
                case ObjRefKind.DefaultTexture:
                    return ScriptedArtifactObjectCodec.ResolveDefaultTexture(r.ReadString());
                default:
                    ok = false;
                    return null;
            }
        }

        static VFXExpressionValueContainerDesc ReadValueContainer(BinaryReader r, out bool ok)
        {
            ok = true;
            var kind = (ValueKind)r.ReadByte();
            uint exprIdx = r.ReadUInt32();
            switch (kind)
            {
                case ValueKind.Int: return new VFXExpressionValueContainerDesc<int> { expressionIndex = exprIdx, value = r.ReadInt32() };
                case ValueKind.UInt: return new VFXExpressionValueContainerDesc<uint> { expressionIndex = exprIdx, value = r.ReadUInt32() };
                case ValueKind.Float: return new VFXExpressionValueContainerDesc<float> { expressionIndex = exprIdx, value = r.ReadSingle() };
                case ValueKind.Vector2: return new VFXExpressionValueContainerDesc<Vector2> { expressionIndex = exprIdx, value = new Vector2(r.ReadSingle(), r.ReadSingle()) };
                case ValueKind.Vector3: return new VFXExpressionValueContainerDesc<Vector3> { expressionIndex = exprIdx, value = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()) };
                case ValueKind.Vector4: return new VFXExpressionValueContainerDesc<Vector4> { expressionIndex = exprIdx, value = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()) };
                case ValueKind.Matrix4x4:
                {
                    Matrix4x4 m = default;
                    for (int i = 0; i < 16; i++) m[i] = r.ReadSingle();
                    return new VFXExpressionValueContainerDesc<Matrix4x4> { expressionIndex = exprIdx, value = m };
                }
                case ValueKind.Bool: return new VFXExpressionValueContainerDesc<bool> { expressionIndex = exprIdx, value = r.ReadBoolean() };
                case ValueKind.Curve:
                {
                    AnimationCurve curve = null;
                    if (r.ReadBoolean())
                    {
                        var pre = (WrapMode)r.ReadInt32();
                        var post = (WrapMode)r.ReadInt32();
                        int n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 28);
                        var keys = new Keyframe[n];
                        for (int i = 0; i < n; i++)
                        {
                            keys[i] = new Keyframe(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle())
                            {
                                weightedMode = (WeightedMode)r.ReadInt32(),
                            };
                        }
                        curve = new AnimationCurve(keys) { preWrapMode = pre, postWrapMode = post };
                    }
                    return new VFXExpressionValueContainerDesc<AnimationCurve> { expressionIndex = exprIdx, value = curve };
                }
                case ValueKind.Gradient:
                {
                    Gradient grad = null;
                    if (r.ReadBoolean())
                    {
                        var mode = (GradientMode)r.ReadInt32();
                        var cs = (ColorSpace)r.ReadInt32();
                        int cn = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 20);
                        var ckeys = new GradientColorKey[cn];
                        for (int i = 0; i < cn; i++)
                            ckeys[i] = new GradientColorKey(new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), r.ReadSingle());
                        int an = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 8);
                        var akeys = new GradientAlphaKey[an];
                        for (int i = 0; i < an; i++)
                            akeys[i] = new GradientAlphaKey(r.ReadSingle(), r.ReadSingle());
                        grad = new Gradient { mode = mode, colorSpace = cs };
                        grad.SetKeys(ckeys, akeys);
                    }
                    return new VFXExpressionValueContainerDesc<Gradient> { expressionIndex = exprIdx, value = grad };
                }
                case ValueKind.TextureValue:
                    return new VFXExpressionValueContainerDesc<Texture> { expressionIndex = exprIdx, value = ReadExternalObjectRef(r, typeof(Texture), out ok) as Texture };
                case ValueKind.TextureObject:
                {
                    var obj = ReadExternalObjectRef(r, typeof(Texture), out ok);
                    return new VFXExpressionObjectValueContainerDesc<Texture> { expressionIndex = exprIdx, instanceID = obj != null ? obj.GetInstanceID() : 0 };
                }
                case ValueKind.MeshValue:
                    return new VFXExpressionValueContainerDesc<Mesh> { expressionIndex = exprIdx, value = ReadExternalObjectRef(r, typeof(Mesh), out ok) as Mesh };
                case ValueKind.MeshObject:
                {
                    var obj = ReadExternalObjectRef(r, typeof(Mesh), out ok);
                    return new VFXExpressionObjectValueContainerDesc<Mesh> { expressionIndex = exprIdx, instanceID = obj != null ? obj.GetInstanceID() : 0 };
                }
                case ValueKind.NullSkinnedMesh:
                    return new VFXExpressionObjectValueContainerDesc<SkinnedMeshRenderer> { expressionIndex = exprIdx, instanceID = 0 };
                case ValueKind.NullGraphicsBuffer:
                    return new VFXExpressionValueContainerDesc<GraphicsBuffer> { expressionIndex = exprIdx, value = null };
                default:
                    ok = false;
                    return null;
            }
        }

        static void WriteExpressions(BinaryWriter w, VFXExpressionDesc[] list)
        {
            list ??= Array.Empty<VFXExpressionDesc>();
            w.Write(list.Length);
            foreach (var e in list)
            {
                w.Write((int)e.op);
                WriteIntArray(w, e.data);
            }
        }

        static VFXExpressionDesc[] ReadExpressions(BinaryReader r)
        {
            int n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 8);
            var arr = new VFXExpressionDesc[n];
            for (int i = 0; i < n; i++)
                arr[i] = new VFXExpressionDesc { op = (VFXExpressionOperation)r.ReadInt32(), data = ReadIntArray(r) };
            return arr;
        }

        static void WriteMappings(BinaryWriter w, VFXMapping[] list)
        {
            list ??= Array.Empty<VFXMapping>();
            w.Write(list.Length);
            foreach (var m in list) { w.Write(m.name ?? ""); w.Write(m.index); }
        }

        static VFXMapping[] ReadMappings(BinaryReader r)
        {
            int n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 5);
            var arr = new VFXMapping[n];
            for (int i = 0; i < n; i++) arr[i] = new VFXMapping(r.ReadString(), r.ReadInt32());
            return arr;
        }

        static void WriteLayout(BinaryWriter w, VFXLayoutElementDesc[] layout)
        {
            layout ??= Array.Empty<VFXLayoutElementDesc>();
            w.Write(layout.Length);
            foreach (var e in layout)
            {
                w.Write(e.name ?? "");
                w.Write((int)e.type);
                w.Write(e.offset.bucket);
                w.Write(e.offset.structure);
                w.Write(e.offset.element);
            }
        }

        static VFXLayoutElementDesc[] ReadLayout(BinaryReader r)
        {
            int n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 17);
            var arr = new VFXLayoutElementDesc[n];
            for (int i = 0; i < n; i++)
                arr[i] = new VFXLayoutElementDesc
                {
                    name = r.ReadString(),
                    type = (VFXValueType)r.ReadInt32(),
                    offset = new VFXLayoutOffset { bucket = r.ReadUInt32(), structure = r.ReadUInt32(), element = r.ReadUInt32() },
                };
            return arr;
        }

        static void WriteGpuBuffer(BinaryWriter w, VFXGPUBufferDesc gb)
        {
            WriteLayout(w, gb.layout);
            w.Write(gb.capacity);
            w.Write((int)gb.target);
            w.Write(gb.size);
            w.Write(gb.stride);
            w.Write((int)gb.mode);
        }

        static VFXGPUBufferDesc ReadGpuBuffer(BinaryReader r) => new VFXGPUBufferDesc
        {
            layout = ReadLayout(r),
            capacity = r.ReadUInt32(),
            target = (GraphicsBuffer.Target)r.ReadInt32(),
            size = r.ReadUInt32(),
            stride = r.ReadUInt32(),
            mode = (ComputeBufferMode)r.ReadInt32(),
        };

        static void WriteIntArray(BinaryWriter w, int[] arr) => ScriptedArtifactObjectCodec.WriteBlittableArray(w, arr);
        static int[] ReadIntArray(BinaryReader r) => ScriptedArtifactObjectCodec.ReadBlittableArray<int>(r);
        static void WriteUIntArray(BinaryWriter w, uint[] arr) => ScriptedArtifactObjectCodec.WriteBlittableArray(w, arr);
        static uint[] ReadUIntArray(BinaryReader r) => ScriptedArtifactObjectCodec.ReadBlittableArray<uint>(r);
    }
}
