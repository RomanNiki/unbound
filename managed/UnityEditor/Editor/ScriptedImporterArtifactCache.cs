using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Persistent content-addressed artifact cache for <see cref="ScriptedImporter"/> outputs under
    /// <see cref="ProjectInfo.UnboundDirectory"/> (<c>Library/Unbound/ScriptedImporterCache/</c>).
    /// Every entry is keyed by a strict SHA-256 hash of the format version, compatibility release
    /// family, active build target, graphics device, color space, scripting defines, active render
    /// pipeline, loaded game assembly content hashes, importer type and version, source asset bytes,
    /// and <c>.meta</c> bytes, plus a dynamically validated dependency manifest covering every
    /// declared and observed source/artifact/custom dependency (including transitive scripted
    /// artifacts). Any mismatch, missing dependency, unsupported object, or corrupt cache file falls
    /// back cleanly to executing <see cref="ScriptedImporter.OnImportAsset"/> and refreshing the entry.
    /// </summary>
    internal static class ScriptedImporterArtifactCache
    {
        internal const int FormatVersion = 4;
        const uint FileMagic = 0x43414953; // "SIAC"
        const string CacheFolderName = "ScriptedImporterCache";
        internal const string UnreadableSentinel = "<unreadable>";

        static readonly bool s_DisabledByEnv = Environment.GetEnvironmentVariable("UNBOUND_DISABLE_SCRIPTED_CACHE") == "1";

        /// <summary>Allow tests to disable/enable or inspect cache statistics cleanly.</summary>
        internal static bool Enabled = !s_DisabledByEnv;
        internal static int Hits;
        internal static int Misses;
        internal static int Saves;
        internal static int Skips;
        internal static int CorruptRecoveries;

        /// <summary>Optional test-only resolver for scripted assets when <see cref="Native.IsReady"/> is false.</summary>
        internal static Func<string, (AssetDatabaseRuntime.AssetInfo Info, Type ImporterType)?> TestScriptedResolver;
        /// <summary>Optional test-only delete override to exercise failed-delete fallback paths deterministically.</summary>
        internal static Action<string> DeleteFileForTests;

        static readonly Dictionary<string, (long Length, long Ticks, string Hash)> s_FileHashes = new Dictionary<string, (long, long, string)>(StringComparer.Ordinal);
        const long LargeFileHashThreshold = 64 * 1024;
        // Small files whose mtime is at least 2 seconds old cannot collide with a same-tick overwrite
        // and are safe to memoize across scripted imports until ClearSessionMemo / AssetDatabase refresh.
        const long MinStableFileAgeTicks = 2 * TimeSpan.TicksPerSecond;
        const int MaxCachedFileHashes = 8192;

        internal static void ClearSessionMemo()
        {
            s_FileHashes.Clear();
        }

        internal static void ResetStats()
        {
            Hits = 0;
            Misses = 0;
            Saves = 0;
            Skips = 0;
            CorruptRecoveries = 0;
            DeleteFileForTests = null;
            s_ForcedReimportGuids.Clear();
            ClearSessionMemo();
        }

        [ThreadStatic] static Stack<DependencyRecorder> s_Recorders;
        static readonly HashSet<string> s_LoggedSkips = new HashSet<string>(StringComparer.Ordinal);
        static readonly HashSet<string> s_ForcedReimportGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static bool IsRecording => s_Recorders != null && s_Recorders.Count > 0;

        internal sealed class DependencyRecorder
        {
            internal readonly string SelfGuid;
            internal readonly string SelfPath;
            internal readonly HashSet<string> SourcePaths = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> SourceGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal readonly HashSet<string> ArtifactPaths = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> ArtifactGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal readonly HashSet<string> CustomDependencies = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> OutputFiles = new HashSet<string>(StringComparer.Ordinal);
            internal readonly List<(string Message, Object Context)> Warnings = new List<(string, Object)>();
            internal bool HasError;
            internal bool HasUnhandledException;

            internal DependencyRecorder(string selfGuid, string selfPath)
            {
                SelfGuid = selfGuid ?? "";
                SelfPath = selfPath ?? "";
            }
        }

        internal struct RecordHandle : IDisposable
        {
            DependencyRecorder m_Recorder;
            internal DependencyRecorder Recorder => m_Recorder;

            internal RecordHandle(DependencyRecorder recorder) => m_Recorder = recorder;

            public void Dispose()
            {
                if (m_Recorder == null) return;
                if (s_Recorders != null && s_Recorders.Count > 0 && ReferenceEquals(s_Recorders.Peek(), m_Recorder))
                    s_Recorders.Pop();
                m_Recorder = null;
            }
        }

        internal static RecordHandle BeginRecording(string guid, string path)
        {
            s_Recorders ??= new Stack<DependencyRecorder>();
            var rec = new DependencyRecorder(guid, path);
            s_Recorders.Push(rec);
            return new RecordHandle(rec);
        }

        internal static void RecordSourcePath(string path)
        {
            if (!IsRecording || string.IsNullOrEmpty(path)) return;
            var norm = NormalizeAssetPath(path);
            if (!string.Equals(norm, s_Recorders.Peek().SelfPath, StringComparison.OrdinalIgnoreCase))
                s_Recorders.Peek().SourcePaths.Add(norm);
        }

        internal static void RecordSourceGuid(GUID guid)
        {
            if (!IsRecording || guid.Empty()) return;
            var hex = guid.ToString().ToLowerInvariant();
            if (!string.Equals(hex, s_Recorders.Peek().SelfGuid, StringComparison.OrdinalIgnoreCase))
                s_Recorders.Peek().SourceGuids.Add(hex);
        }

        internal static void RecordArtifactPath(string path)
        {
            if (!IsRecording || string.IsNullOrEmpty(path)) return;
            var norm = NormalizeAssetPath(path);
            if (!string.Equals(norm, s_Recorders.Peek().SelfPath, StringComparison.OrdinalIgnoreCase))
                s_Recorders.Peek().ArtifactPaths.Add(norm);
        }

        internal static void RecordArtifactGuid(GUID guid)
        {
            if (!IsRecording || guid.Empty()) return;
            RecordArtifactGuid(guid.ToString());
        }

        internal static void RecordArtifactGuid(string guid)
        {
            if (!IsRecording || string.IsNullOrEmpty(guid)) return;
            var hex = guid.ToLowerInvariant();
            if (UnityYamlWriter.Writer.IsBuiltinGuid(hex)) return;
            if (!string.Equals(hex, s_Recorders.Peek().SelfGuid, StringComparison.OrdinalIgnoreCase))
                s_Recorders.Peek().ArtifactGuids.Add(hex);
        }

        internal static void RecordCustomDependency(string dependency)
        {
            if (!IsRecording) return;
            s_Recorders.Peek().CustomDependencies.Add(dependency ?? "");
        }

        internal static void RecordOutputArtifactFile(string fileName)
        {
            if (!IsRecording || string.IsNullOrEmpty(fileName)) return;
            s_Recorders.Peek().OutputFiles.Add(fileName);
        }

        internal static void RecordImportError()
        {
            if (!IsRecording) return;
            s_Recorders.Peek().HasError = true;
        }

        internal static void RecordUnhandledException()
        {
            if (!IsRecording) return;
            s_Recorders.Peek().HasUnhandledException = true;
        }

        internal static void RecordImportWarning(string msg, Object obj)
        {
            if (!IsRecording) return;
            s_Recorders.Peek().Warnings.Add((msg ?? "", obj));
        }

        internal static void RecordObservedAsset(string guid)
        {
            if (!IsRecording || string.IsNullOrEmpty(guid)) return;
            RecordArtifactGuid(guid);
        }

        // ------------------------------------------------------------------ Cache paths & keys

        static string CacheDirectoryRoot()
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath) && string.IsNullOrEmpty(ProjectInfo.UnboundDirectoryPath))
                return null;
            return ProjectInfo.UnboundPath(CacheFolderName, "v" + FormatVersion);
        }

        internal static string CacheFilePath(string guid)
        {
            var root = CacheDirectoryRoot();
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(guid)) return null;
            var clean = guid.ToLowerInvariant();
            var prefix = clean.Length >= 2 ? clean.Substring(0, 2) : "00";
            return Path.Combine(root, prefix, $"{clean}_{(int)EditorUserBuildSettingsInfo.ActiveBuildTarget}.bin");
        }

        /// <summary>Deletes the cached artifact for <paramref name="guid"/> on disk. If the file
        /// still exists after deletion fails, records <paramref name="guid"/> in
        /// <see cref="s_ForcedReimportGuids"/> until a later deletion or <see cref="TrySave"/>
        /// overwrite succeeds.</summary>
        internal static bool InvalidateAsset(string guid)
        {
            ClearSessionMemo();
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

        /// <summary>Invalidates <paramref name="guid"/> for an explicit reimport (e.g.
        /// <see cref="AssetImporter.SaveAndReimport"/>, <see cref="AssetImporterEditor.SaveChanges"/>,
        /// or <see cref="AssetDatabase.ImportAsset(string, ImportAssetOptions)"/>).</summary>
        internal static void InvalidateForReimport(string guid) => InvalidateAsset(guid);

        internal static int ImporterVersionOf(Type importerType)
        {
            if (importerType == null) return 0;
            if (importerType.GetCustomAttributes(typeof(ScriptedImporterAttribute), false) is { Length: > 0 } attrs)
                return ((ScriptedImporterAttribute)attrs[0]).version;
            return 0;
        }

        internal static bool IsUnreadable(string hash) => string.Equals(hash, UnreadableSentinel, StringComparison.Ordinal);

        internal static bool HashMatches(string actual, string expected) =>
            !IsUnreadable(actual) && !IsUnreadable(expected) && string.Equals(actual, expected, StringComparison.Ordinal);

        internal static bool AppendEnvironmentKey(StringBuilder sb, Dictionary<string, string> hashMemo)
        {
            sb.Append("family=").Append((int)Compat.Family).Append('|').Append(ProjectInfo.UnityVersion ?? "").Append('\n');
            sb.Append("target=").Append((int)EditorUserBuildSettingsInfo.ActiveBuildTarget)
              .Append('|').Append((int)EditorUserBuildSettingsInfo.ActiveGroup).Append('\n');
            sb.Append("gfx=").Append((int)GraphicsDeviceProfile.Current.Type).Append('\n');
            sb.Append("color=").Append((int)QualitySettings.activeColorSpace).Append('\n');
            sb.Append("defines=");
            var defines = ProjectInfo.Defines;
            if (defines != null && defines.Length > 0)
            {
                var sorted = (string[])defines.Clone();
                Array.Sort(sorted, StringComparer.Ordinal);
                for (int i = 0; i < sorted.Length; i++)
                {
                    if (i > 0) sb.Append(';');
                    sb.Append(sorted[i]);
                }
            }
            sb.Append('\n');
            if (!AppendRenderPipelineKey(sb, hashMemo)) return false;
            sb.Append("domain=").Append(GameDomain.AllAssembliesContentHash ?? "").Append('\n');
            return true;
        }

        internal static string ComputeCompositeKey(
            AssetDatabaseRuntime.AssetInfo info,
            Type importerType,
            Dictionary<string, string> hashMemo,
            int payloadVersion = ScriptedArtifactObjectCodec.PayloadVersion)
        {
            var sb = new StringBuilder(512);
            sb.Append("v=").Append(FormatVersion)
              .Append("|codec=").Append(payloadVersion).Append('\n');
            if (!AppendEnvironmentKey(sb, hashMemo)) return null;
            sb.Append("impType=").Append(importerType.FullName).Append('|').Append(importerType.Assembly.GetName().Name)
              .Append('|').Append(GameDomain.AssemblyContentHash(importerType.Assembly))
              .Append("|ver=").Append(ImporterVersionOf(importerType)).Append('\n');
            sb.Append("asset=").Append(info.Guid).Append('|').Append(info.Path)
              .Append('|').Append(info.Importer ?? "").Append('|').Append(info.ImporterFileId)
              .Append('|').Append(info.ImporterOverride ? '1' : '0').Append('\n');
            var srcHash = HashFile(info.File, hashMemo);
            var metaHash = HashFile(string.IsNullOrEmpty(info.File) ? null : info.File + ".meta", hashMemo);
            if (IsUnreadable(srcHash) || IsUnreadable(metaHash)) return null;
            sb.Append("src=").Append(srcHash).Append('\n');
            sb.Append("meta=").Append(metaHash).Append('\n');
            return Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        static bool AppendRenderPipelineKey(StringBuilder sb, Dictionary<string, string> hashMemo)
        {
            sb.Append("rp=");
            var rp = GraphicsSettings.currentRenderPipeline;
            if (rp == null)
            {
                sb.Append("none\n");
                return true;
            }
            if (AssetDatabaseRuntime.TryGetLocation(rp, out var rpGuid, out var rpFileId) && !string.IsNullOrEmpty(rpGuid))
            {
                var rpFile = ResolvePhysicalFileByGuid(rpGuid, out _);
                var rpHash = HashFile(rpFile, hashMemo);
                var rpMetaHash = HashFile(string.IsNullOrEmpty(rpFile) ? null : rpFile + ".meta", hashMemo);
                if (IsUnreadable(rpHash) || IsUnreadable(rpMetaHash)) return false;
                sb.Append(rpGuid).Append(':').Append(rpFileId).Append(':')
                  .Append(rpHash).Append(':')
                  .Append(rpMetaHash).Append('\n');
            }
            else
            {
                sb.Append("mem:").Append(rp.GetType().FullName).Append('\n');
            }
            return true;
        }

        // ------------------------------------------------------------------ TryLoad / TrySave

        internal static bool TryLoad(AssetDatabaseRuntime.AssetInfo info, Type importerType, out LoadedFile file)
        {
            file = null;
            if (!Enabled || info == null || importerType == null || string.IsNullOrEmpty(info.Guid) || string.IsNullOrEmpty(info.File))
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
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!TryValidateAndRead(cachePath, info, importerType, hashMemo, validatedStamps, visited, readPayload: true,
                    out _, out var warnings, out var payload, out bool corrupt))
            {
                if (corrupt)
                {
                    CorruptRecoveries++;
                    TryDeleteQuietly(cachePath);
                }
                Misses++;
                if (perfStart != 0) Trace.Perf("scripted-cache miss", perfStart);
                return false;
            }

            if (!ScriptedArtifactObjectCodec.TryDeserialize(payload, info.Path, info.Guid, out file, out var err))
            {
                CorruptRecoveries++;
                TryDeleteQuietly(cachePath);
                if (Trace.PerfOn && Native.IsReady)
                    Native.Log(3, $"[trace] scripted-cache: deserialize failed for {info.Path}: {err}");
                Misses++;
                if (perfStart != 0) Trace.Perf("scripted-cache miss", perfStart);
                return false;
            }

            // Replay recorded import warnings so log output stays faithful to a fresh import.
            if (warnings != null && warnings.Count > 0)
            {
                foreach (var (msg, targetFileId) in warnings)
                {
                    Object ctxObj = targetFileId != 0 && file.Objects.TryGetValue(targetFileId, out var o) ? o : null;
                    Debug.LogWarning($"{info.Path}: {msg}", ctxObj);
                }
            }

            Hits++;
            if (perfStart != 0) Trace.Perf("scripted-cache hit", perfStart);
            return true;
        }

        internal static void TrySave(
            AssetDatabaseRuntime.AssetInfo info,
            Type importerType,
            ScriptedImporter importer,
            LoadedFile file,
            DependencyRecorder recorded)
        {
            if (!Enabled || info == null || importerType == null || file == null || recorded == null)
                return;
            if (string.IsNullOrEmpty(info.Guid) || string.IsNullOrEmpty(info.File))
                return;
            var cachePath = CacheFilePath(info.Guid);
            if (string.IsNullOrEmpty(cachePath)) return;
            if (recorded.HasUnhandledException)
            {
                InvalidateAsset(info.Guid);
                Skips++;
                return;
            }

            if (!ScriptedArtifactObjectCodec.TrySerialize(file, info.Path, info.Guid, out var payload, out var externalGuids, out var skipReason))
            {
                InvalidateAsset(info.Guid);
                Skips++;
                if (s_LoggedSkips.Add(info.Path) && Trace.PerfOn && Native.IsReady)
                    Native.Log(3, $"[trace] scripted-cache: skip {importerType.Name} '{info.Path}': {skipReason}");
                return;
            }

            // Merge every non-builtin external GUID emitted by the codec into the dependency manifest.
            if (externalGuids != null)
            {
                foreach (var extGuid in externalGuids)
                {
                    if (!string.Equals(extGuid, info.Guid, StringComparison.OrdinalIgnoreCase))
                        recorded.ArtifactGuids.Add(extGuid);
                }
            }

            // Include externalObjects remaps as artifact dependencies without eagerly loading unloaded remaps.
            if (importer != null)
            {
                foreach (var extGuid in importer.ExternalObjectGuids())
                    recorded.ArtifactGuids.Add(extGuid.ToLowerInvariant());
            }

            var hashMemo = new Dictionary<string, string>(StringComparer.Ordinal);
            var validatedStamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var compositeKey = ComputeCompositeKey(info, importerType, hashMemo);
            if (string.IsNullOrEmpty(compositeKey))
            {
                InvalidateAsset(info.Guid);
                Skips++;
                return;
            }
            var manifest = BuildManifest(info, file, recorded, hashMemo, validatedStamps, out string manifestError);
            if (manifest == null)
            {
                InvalidateAsset(info.Guid);
                Skips++;
                if (s_LoggedSkips.Add(info.Path) && Trace.PerfOn && Native.IsReady)
                    Native.Log(3, $"[trace] scripted-cache: skip manifest for {importerType.Name} '{info.Path}': {manifestError}");
                return;
            }

            byte[] manifestBytes;
            using (var ms = new MemoryStream(512))
            using (var mw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteManifest(mw, manifest);
                mw.Flush();
                manifestBytes = ms.ToArray();
            }

            // Compute ArtifactStamp = SHA-256(compositeKey || manifestBytes || payload) for transitive dependents.
            string stamp;
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                hasher.AppendData(Encoding.UTF8.GetBytes(compositeKey));
                hasher.AppendData(manifestBytes);
                hasher.AppendData(payload);
                stamp = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }

            string tempPath = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
                tempPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var bw = new BinaryWriter(fs, Encoding.UTF8))
                {
                    bw.Write(FileMagic);
                    bw.Write(FormatVersion);
                    bw.Write(compositeKey);
                    bw.Write(stamp);
                    bw.Write(manifestBytes.Length);
                    bw.Write(manifestBytes);
                    bw.Write(payload.Length);
                    bw.Write(payload);
                }
                File.Move(tempPath, cachePath, overwrite: true);
                tempPath = null;
                s_ForcedReimportGuids.Remove(info.Guid);
                Saves++;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                if (tempPath != null) TryDeleteQuietly(tempPath);
                if (Trace.PerfOn && Native.IsReady)
                    Native.Log(3, $"[trace] scripted-cache: write failed for '{info.Path}': {e.Message}");
            }
        }

        // ------------------------------------------------------------------ Manifest types & validation

        sealed class DependencyManifest
        {
            internal readonly List<(string Path, bool Exists, string FileHash, string MetaHash)> SourcePaths = new();
            internal readonly List<(string Guid, string ResolvedPath, bool Exists, string FileHash, string MetaHash)> SourceGuids = new();
            internal readonly List<(string Guid, string Path, bool Exists, string FileHash, string MetaHash, bool IsScripted, string DepStamp)> ArtifactDeps = new();
            internal readonly List<(string Name, bool Registered, string Hash128)> CustomDeps = new();
            internal readonly List<(string FileName, string FileHash)> OutputFiles = new();
            internal readonly List<(string Message, long TargetFileId)> Warnings = new();
        }

        static DependencyManifest BuildManifest(
            AssetDatabaseRuntime.AssetInfo selfInfo,
            LoadedFile file,
            DependencyRecorder recorded,
            Dictionary<string, string> hashMemo,
            Dictionary<string, string> validatedStamps,
            out string error)
        {
            error = null;
            var m = new DependencyManifest();

            foreach (var path in Sorted(recorded.SourcePaths))
            {
                var phys = ResolvePhysicalFileByPath(path);
                bool exists = !string.IsNullOrEmpty(phys) && File.Exists(phys);
                var fh = exists ? HashFile(phys, hashMemo) : "";
                var mh = exists ? HashFile(phys + ".meta", hashMemo) : "";
                if (IsUnreadable(fh) || IsUnreadable(mh)) { error = $"unreadable source dependency '{path}'"; return null; }
                m.SourcePaths.Add((path, exists, fh, mh));
            }

            foreach (var g in Sorted(recorded.SourceGuids))
            {
                var phys = ResolvePhysicalFileByGuid(g, out var resolvedPath);
                bool exists = !string.IsNullOrEmpty(phys) && File.Exists(phys);
                var fh = exists ? HashFile(phys, hashMemo) : "";
                var mh = exists ? HashFile(phys + ".meta", hashMemo) : "";
                if (IsUnreadable(fh) || IsUnreadable(mh)) { error = $"unreadable source guid dependency '{g}'"; return null; }
                m.SourceGuids.Add((g, resolvedPath ?? "", exists, fh, mh));
            }

            // Merge ArtifactPaths into ArtifactDeps (by GUID when existing, or by path with exists=false when missing).
            var seenArtifactGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var artifactEntries = new List<(string Guid, string Path)>();
            foreach (var g in Sorted(recorded.ArtifactGuids))
            {
                if (string.Equals(g, selfInfo.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                if (seenArtifactGuids.Add(g))
                    artifactEntries.Add((g, ResolveAssetPathByGuid(g) ?? ""));
            }
            foreach (var p in Sorted(recorded.ArtifactPaths))
            {
                if (string.Equals(p, selfInfo.Path, StringComparison.OrdinalIgnoreCase)) continue;
                var g = ResolveGuidByPath(p);
                if (!string.IsNullOrEmpty(g))
                {
                    if (string.Equals(g, selfInfo.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                    if (seenArtifactGuids.Add(g))
                        artifactEntries.Add((g, p));
                }
                else
                {
                    // Missing artifact path: record with empty GUID and exists=false so creating it later invalidates.
                    artifactEntries.Add(("", p));
                }
            }

            foreach (var (depGuid, depPath) in artifactEntries)
            {
                string phys = !string.IsNullOrEmpty(depGuid)
                    ? ResolvePhysicalFileByGuid(depGuid, out var resolved)
                    : ResolvePhysicalFileByPath(depPath);
                string finalPath = !string.IsNullOrEmpty(depPath) ? depPath : (ResolveAssetPathByGuid(depGuid) ?? "");
                bool exists = !string.IsNullOrEmpty(phys) && File.Exists(phys);
                string fileHash = exists ? HashFile(phys, hashMemo) : "";
                string metaHash = exists ? HashFile(phys + ".meta", hashMemo) : "";
                if (IsUnreadable(fileHash) || IsUnreadable(metaHash)) { error = $"unreadable artifact dependency '{finalPath}'"; return null; }
                bool isScripted = false;
                string depStamp = "";
                if (exists && !string.IsNullOrEmpty(depGuid)
                    && TryGetScriptedDepStamp(depGuid, hashMemo, validatedStamps, out bool depIsScripted, out var stamp))
                {
                    isScripted = depIsScripted;
                    if (isScripted)
                    {
                        if (string.IsNullOrEmpty(stamp))
                        {
                            // A scripted dependency was not cached or its cache is invalid, so we cannot
                            // soundly verify transitive freshness for this dependent artifact.
                            error = $"scripted dependency '{finalPath}' ({depGuid}) has no valid cached stamp";
                            return null;
                        }
                        depStamp = stamp;
                    }
                }
                m.ArtifactDeps.Add((depGuid, finalPath, exists, fileHash, metaHash, isScripted, depStamp));
            }

            foreach (var depName in Sorted(recorded.CustomDependencies))
            {
                bool reg = AssetDatabase.TryGetCustomDependencyHash(depName, out var h);
                m.CustomDeps.Add((depName, reg, reg ? h.ToString() : ""));
            }

            if (recorded.OutputFiles.Count > 0)
            {
                var outDir = ProjectInfo.UnboundPath("ImportArtifacts", selfInfo.Guid);
                foreach (var rel in Sorted(recorded.OutputFiles))
                {
                    var full = Path.Combine(outDir, rel);
                    if (!File.Exists(full))
                    {
                        error = $"output artifact file '{rel}' does not exist";
                        return null;
                    }
                    var oh = HashFile(full, hashMemo);
                    if (IsUnreadable(oh)) { error = $"unreadable output artifact file '{rel}'"; return null; }
                    m.OutputFiles.Add((rel, oh));
                }
            }

            if (recorded.Warnings.Count > 0)
            {
                var objToId = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
                foreach (var kv in file.Objects)
                    if (kv.Value != null) objToId[kv.Value] = kv.Key;
                foreach (var (msg, ctxObj) in recorded.Warnings)
                {
                    long fid = ctxObj != null && objToId.TryGetValue(ctxObj, out var id) ? id : 0;
                    m.Warnings.Add((msg, fid));
                }
            }

            return m;
        }

        static bool TryResolveScriptedAsset(string depGuid, out AssetDatabaseRuntime.AssetInfo depInfo, out Type depImporterType)
        {
            depInfo = null;
            depImporterType = null;
            if (TestScriptedResolver != null)
            {
                var testRes = TestScriptedResolver(depGuid);
                if (testRes != null && testRes.Value.Info != null && testRes.Value.ImporterType != null)
                {
                    depInfo = testRes.Value.Info;
                    depImporterType = testRes.Value.ImporterType;
                    return true;
                }
                return false;
            }
            if (!Native.IsReady) return false;
            if (!AssetDatabaseRuntime.TryInfo(depGuid, out depInfo)) return false;
            if (depInfo == null || depInfo.Kind != "scripted") return false;
            if (!ScriptedImports.ImportsAsset(depInfo.Importer, depInfo.ImporterFileId, depInfo.Path, depInfo.ImporterOverride))
                return false;
            depImporterType = string.IsNullOrEmpty(depInfo.Importer) ? null : GameDomain.ResolveScript(depInfo.Importer, depInfo.ImporterFileId);
            return depImporterType != null && typeof(ScriptedImporter).IsAssignableFrom(depImporterType) && !depImporterType.IsAbstract;
        }

        internal static bool TryGetScriptedDepStamp(
            string depGuid,
            Dictionary<string, string> hashMemo,
            Dictionary<string, string> validatedStamps,
            out bool isScripted,
            out string stamp)
        {
            isScripted = false;
            stamp = null;
            if (!TryResolveScriptedAsset(depGuid, out var depInfo, out var depImporterType))
                return false;
            isScripted = true;
            if (s_ForcedReimportGuids.Contains(depGuid)) return true;
            if (validatedStamps != null && validatedStamps.TryGetValue(depGuid, out var cachedStamp))
            {
                stamp = cachedStamp;
                return true;
            }
            var depCachePath = CacheFilePath(depGuid);
            if (string.IsNullOrEmpty(depCachePath) || !File.Exists(depCachePath)) return true;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!TryValidateAndRead(depCachePath, depInfo, depImporterType, hashMemo, validatedStamps, visited, readPayload: false,
                    out var actualStamp, out _, out _, out bool corrupt))
            {
                if (corrupt) TryDeleteQuietly(depCachePath);
                return true;
            }
            stamp = actualStamp;
            return true;
        }

        static bool TryValidateAndRead(
            string cachePath,
            AssetDatabaseRuntime.AssetInfo info,
            Type importerType,
            Dictionary<string, string> hashMemo,
            Dictionary<string, string> validatedStamps,
            HashSet<string> visited,
            bool readPayload,
            out string stamp,
            out List<(string Message, long TargetFileId)> warnings,
            out byte[] payload,
            out bool corrupt)
        {
            stamp = null;
            warnings = null;
            payload = null;
            corrupt = false;
            if (!visited.Add(info.Guid)) return false;

            try
            {
                using var fs = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
                using var br = new BinaryReader(fs, Encoding.UTF8);
                if (fs.Length < 20) { corrupt = true; return false; }
                if (br.ReadUInt32() != FileMagic) { corrupt = true; return false; }
                if (br.ReadInt32() != FormatVersion) { corrupt = true; return false; }

                string storedKey = br.ReadString();
                string storedStamp = br.ReadString();
                int manifestLen = br.ReadInt32();
                if (manifestLen < 0 || manifestLen > fs.Length - fs.Position) { corrupt = true; return false; }
                var manifestBytes = br.ReadBytes(manifestLen);
                if (manifestBytes.Length != manifestLen) { corrupt = true; return false; }

                int payloadLen = br.ReadInt32();
                if (payloadLen < 0 || payloadLen > fs.Length - fs.Position) { corrupt = true; return false; }
                if (fs.Position + payloadLen != fs.Length) { corrupt = true; return false; }

                var expectedKey = ComputeCompositeKey(info, importerType, hashMemo);
                if (string.IsNullOrEmpty(expectedKey) || !string.Equals(storedKey, expectedKey, StringComparison.Ordinal))
                    return false;

                DependencyManifest manifest;
                using (var ms = new MemoryStream(manifestBytes, writable: false))
                using (var mr = new BinaryReader(ms, Encoding.UTF8))
                    manifest = ReadManifest(mr);

                if (!ValidateManifest(info, manifest, hashMemo, validatedStamps, visited))
                    return false;

                stamp = storedStamp;
                validatedStamps?[info.Guid] = storedStamp;
                warnings = manifest.Warnings;
                if (readPayload)
                {
                    payload = br.ReadBytes(payloadLen);
                    if (payload.Length != payloadLen) { corrupt = true; return false; }
                }
                return true;
            }
            catch (Exception e) when (e is EndOfStreamException || e is InvalidDataException || e is FormatException
                || e is ArgumentOutOfRangeException || e is OverflowException)
            {
                corrupt = true;
                return false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        static bool ValidateManifest(
            AssetDatabaseRuntime.AssetInfo selfInfo,
            DependencyManifest m,
            Dictionary<string, string> hashMemo,
            Dictionary<string, string> validatedStamps,
            HashSet<string> visited)
        {
            foreach (var (path, expectedExists, expectedHash, expectedMetaHash) in m.SourcePaths)
            {
                var phys = ResolvePhysicalFileByPath(path);
                bool exists = !string.IsNullOrEmpty(phys) && File.Exists(phys);
                if (exists != expectedExists) return false;
                if (exists)
                {
                    if (!HashMatches(HashFile(phys, hashMemo), expectedHash)) return false;
                    if (!HashMatches(HashFile(phys + ".meta", hashMemo), expectedMetaHash)) return false;
                }
            }

            foreach (var (guid, expectedPath, expectedExists, expectedHash, expectedMetaHash) in m.SourceGuids)
            {
                var phys = ResolvePhysicalFileByGuid(guid, out var resolvedPath);
                if (!string.Equals(resolvedPath ?? "", expectedPath, StringComparison.Ordinal)) return false;
                bool exists = !string.IsNullOrEmpty(phys) && File.Exists(phys);
                if (exists != expectedExists) return false;
                if (exists)
                {
                    if (!HashMatches(HashFile(phys, hashMemo), expectedHash)) return false;
                    if (!HashMatches(HashFile(phys + ".meta", hashMemo), expectedMetaHash)) return false;
                }
            }

            foreach (var (depGuid, depPath, expectedExists, expectedHash, expectedMetaHash, isScripted, expectedDepStamp) in m.ArtifactDeps)
            {
                if (!ValidateArtifactDep(depGuid, depPath, expectedExists, expectedHash, expectedMetaHash,
                        isScripted, expectedDepStamp, hashMemo, validatedStamps, visited))
                    return false;
            }

            foreach (var (name, expectedRegistered, expectedHash) in m.CustomDeps)
            {
                bool reg = AssetDatabase.TryGetCustomDependencyHash(name, out var h);
                if (reg != expectedRegistered) return false;
                if (reg && !string.Equals(h.ToString(), expectedHash, StringComparison.Ordinal)) return false;
            }

            if (m.OutputFiles.Count > 0)
            {
                var outDir = ProjectInfo.UnboundPath("ImportArtifacts", selfInfo.Guid);
                foreach (var (rel, expectedHash) in m.OutputFiles)
                {
                    var full = Path.Combine(outDir, rel);
                    if (!File.Exists(full)) return false;
                    if (!HashMatches(HashFile(full, hashMemo), expectedHash)) return false;
                }
            }

            return true;
        }

        internal static bool ValidateArtifactDep(
            string depGuid,
            string depPath,
            bool expectedExists,
            string expectedHash,
            string expectedMetaHash,
            bool isScripted,
            string expectedDepStamp,
            Dictionary<string, string> hashMemo,
            Dictionary<string, string> validatedStamps,
            HashSet<string> visited)
        {
            if (string.IsNullOrEmpty(depGuid))
            {
                // Previously missing path: ensure it still doesn't exist.
                var missingGuid = ResolveGuidByPath(depPath);
                if (!string.IsNullOrEmpty(missingGuid)) return false;
                var physMissing = ResolvePhysicalFileByPath(depPath);
                if (!string.IsNullOrEmpty(physMissing) && File.Exists(physMissing)) return false;
                return true;
            }

            var phys = ResolvePhysicalFileByGuid(depGuid, out var resolvedPath);
            if (!string.IsNullOrEmpty(depPath) && !string.IsNullOrEmpty(resolvedPath)
                && !string.Equals(resolvedPath, depPath, StringComparison.OrdinalIgnoreCase))
                return false;
            bool exists = !string.IsNullOrEmpty(phys) && File.Exists(phys);
            if (exists != expectedExists) return false;
            if (!exists) return true;
            if (!HashMatches(HashFile(phys, hashMemo), expectedHash)) return false;
            if (!HashMatches(HashFile(phys + ".meta", hashMemo), expectedMetaHash)) return false;
            if (isScripted && !ValidateTransitiveScriptedDep(depGuid, expectedDepStamp, hashMemo, validatedStamps, visited))
                return false;
            return true;
        }

        internal static bool ValidateTransitiveScriptedDep(
            string depGuid,
            string expectedStamp,
            Dictionary<string, string> hashMemo,
            Dictionary<string, string> validatedStamps,
            HashSet<string> visited)
        {
            if (string.IsNullOrEmpty(expectedStamp)) return false;
            if (s_ForcedReimportGuids.Contains(depGuid)) return false;
            if (validatedStamps != null && validatedStamps.TryGetValue(depGuid, out var memoStamp)
                && string.Equals(memoStamp, expectedStamp, StringComparison.Ordinal))
                return true;
            var depCachePath = CacheFilePath(depGuid);
            if (string.IsNullOrEmpty(depCachePath) || !File.Exists(depCachePath)) return false;
            if (!TryResolveScriptedAsset(depGuid, out var depInfo, out var depImporterType))
                return false;
            var branchVisited = new HashSet<string>(visited, StringComparer.OrdinalIgnoreCase);
            if (!TryValidateAndRead(depCachePath, depInfo, depImporterType, hashMemo, validatedStamps, branchVisited, readPayload: false,
                    out var actualStamp, out _, out _, out bool corrupt))
            {
                if (corrupt) TryDeleteQuietly(depCachePath);
                return false;
            }
            return string.Equals(actualStamp, expectedStamp, StringComparison.Ordinal);
        }

        static void WriteManifest(BinaryWriter w, DependencyManifest m)
        {
            w.Write(m.SourcePaths.Count);
            foreach (var (p, ex, fh, mh) in m.SourcePaths) { w.Write(p); w.Write(ex); w.Write(fh); w.Write(mh); }

            w.Write(m.SourceGuids.Count);
            foreach (var (g, rp, ex, fh, mh) in m.SourceGuids) { w.Write(g); w.Write(rp); w.Write(ex); w.Write(fh); w.Write(mh); }

            w.Write(m.ArtifactDeps.Count);
            foreach (var (g, p, ex, fh, mh, isScr, st) in m.ArtifactDeps)
            { w.Write(g); w.Write(p); w.Write(ex); w.Write(fh); w.Write(mh); w.Write(isScr); w.Write(st); }

            w.Write(m.CustomDeps.Count);
            foreach (var (n, reg, h) in m.CustomDeps) { w.Write(n); w.Write(reg); w.Write(h); }

            w.Write(m.OutputFiles.Count);
            foreach (var (f, fh) in m.OutputFiles) { w.Write(f); w.Write(fh); }

            w.Write(m.Warnings.Count);
            foreach (var (msg, fid) in m.Warnings) { w.Write(msg); w.Write(fid); }
        }

        static DependencyManifest ReadManifest(BinaryReader r)
        {
            var m = new DependencyManifest();
            int n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 4);
            for (int i = 0; i < n; i++) m.SourcePaths.Add((r.ReadString(), r.ReadBoolean(), r.ReadString(), r.ReadString()));

            n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 5);
            for (int i = 0; i < n; i++) m.SourceGuids.Add((r.ReadString(), r.ReadString(), r.ReadBoolean(), r.ReadString(), r.ReadString()));

            n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 7);
            for (int i = 0; i < n; i++) m.ArtifactDeps.Add((r.ReadString(), r.ReadString(), r.ReadBoolean(), r.ReadString(), r.ReadString(), r.ReadBoolean(), r.ReadString()));

            n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 3);
            for (int i = 0; i < n; i++) m.CustomDeps.Add((r.ReadString(), r.ReadBoolean(), r.ReadString()));

            n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 2);
            for (int i = 0; i < n; i++) m.OutputFiles.Add((r.ReadString(), r.ReadString()));

            n = ScriptedArtifactObjectCodec.ReadCheckedCount(r, 9);
            for (int i = 0; i < n; i++) m.Warnings.Add((r.ReadString(), r.ReadInt64()));

            return m;
        }

        // ------------------------------------------------------------------ File & path helpers

        static List<string> Sorted(HashSet<string> set)
        {
            var list = new List<string>(set);
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        static string NormalizeAssetPath(string path) => (path ?? "").Replace('\\', '/').Trim();

        internal static string ResolveGuidByPath(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return null;
            if (!Native.IsReady) return null;
            try
            {
                var g = AssetDatabase.AssetPathToGUID(assetPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                return string.IsNullOrEmpty(g) ? null : g.ToLowerInvariant();
            }
            catch (Exception) { return null; }
        }

        internal static string ResolveAssetPathByGuid(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            if (AssetDatabaseRuntime.PathOf(guid) is { Length: > 0 } known) return known;
            if (!Native.IsReady) return null;
            try
            {
                var p = AssetDatabase.GUIDToAssetPath(guid);
                return string.IsNullOrEmpty(p) ? null : p;
            }
            catch (Exception) { return null; }
        }

        internal static string ResolvePhysicalFileByPath(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return null;
            if (Path.IsPathRooted(assetPath)) return assetPath;
            if (Native.IsReady)
            {
                var g = ResolveGuidByPath(assetPath);
                if (!string.IsNullOrEmpty(g))
                {
                    try
                    {
                        var info = AssetDatabaseRuntime.Info(g);
                        if (!string.IsNullOrEmpty(info?.File)) return info.File;
                    }
                    catch (Exception) { }
                }
            }
            if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                if (assetPath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = assetPath.Substring("Packages/".Length);
                    int slash = rest.IndexOf('/');
                    var pkgName = slash < 0 ? rest : rest.Substring(0, slash);
                    foreach (var pkg in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
                    {
                        if (string.Equals(pkg.name, pkgName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(pkg.resolvedPath))
                            return slash < 0 ? pkg.resolvedPath : Path.Combine(pkg.resolvedPath, rest.Substring(slash + 1));
                    }
                }
                return Path.Combine(ProjectInfo.ProjectPath, assetPath);
            }
            return null;
        }

        internal static string ResolvePhysicalFileByGuid(string guid, out string assetPath)
        {
            assetPath = ResolveAssetPathByGuid(guid);
            if (string.IsNullOrEmpty(guid)) return null;
            if (TestScriptedResolver != null)
            {
                var testRes = TestScriptedResolver(guid);
                if (testRes != null && testRes.Value.Info != null)
                {
                    if (!string.IsNullOrEmpty(testRes.Value.Info.Path)) assetPath = testRes.Value.Info.Path;
                    if (!string.IsNullOrEmpty(testRes.Value.Info.File)) return testRes.Value.Info.File;
                }
            }
            if (Native.IsReady)
            {
                try
                {
                    var info = AssetDatabaseRuntime.Info(guid);
                    if (info != null)
                    {
                        if (!string.IsNullOrEmpty(info.Path)) assetPath = info.Path;
                        if (!string.IsNullOrEmpty(info.File)) return info.File;
                    }
                }
                catch (Exception) { }
            }
            return !string.IsNullOrEmpty(assetPath) ? ResolvePhysicalFileByPath(assetPath) : null;
        }

        internal static string HashFile(string fullPath, Dictionary<string, string> memo)
        {
            if (string.IsNullOrEmpty(fullPath)) return "";
            if (memo != null && memo.TryGetValue(fullPath, out var cached)) return cached;
            string result;
            try
            {
                var fi = new FileInfo(fullPath);
                if (!fi.Exists) result = "<missing>";
                else
                {
                    long len = fi.Length;
                    long ticks = fi.LastWriteTimeUtc.Ticks;
                    bool cacheable = len >= LargeFileHashThreshold || (DateTime.UtcNow.Ticks - ticks) >= MinStableFileAgeTicks;
                    if (cacheable
                        && s_FileHashes.TryGetValue(fullPath, out var entry)
                        && entry.Length == len && entry.Ticks == ticks)
                    {
                        result = entry.Hash;
                    }
                    else
                    {
                        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
                        result = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                        if (cacheable)
                        {
                            if (s_FileHashes.Count >= MaxCachedFileHashes) s_FileHashes.Clear();
                            s_FileHashes[fullPath] = (len, ticks, result);
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                result = UnreadableSentinel;
            }
            if (memo != null) memo[fullPath] = result;
            return result;
        }

        static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        static void TryDeleteQuietly(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }
    }
}
