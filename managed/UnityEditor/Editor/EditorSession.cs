using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Unbound.Editor
{
    /// <summary>
    /// Edit and Play modes of Unbound's Editor. A regular `unbound run` plays until the session ends.
    /// Editor tests and Multiplayer Play Mode clones start in Edit mode, where only Editor updates
    /// and scripts that run in Edit mode are active. Play transitions keep the managed domain.
    /// </summary>
    internal static class EditorSession
    {
        /// <summary>Optional MCP hooks registered by <c>Unbound.Mcp</c>.</summary>
        internal static Action<bool> OnClosePrefabEditSessions;
        internal static Action OnClearCustomEditorCache;

        /// <summary>The session started in Edit mode, as a test or virtual player.</summary>
        internal static bool StartedInEditMode
        {
            get => Unbound.Runtime.EditorSession.StartedInEditMode;
            set => Unbound.Runtime.EditorSession.StartedInEditMode = value;
        }

        /// <summary>The session is an interactive `unbound edit` session with MCP control:
        /// keeps a collectible domain for in-process reloads and snapshots/restores all open
        /// Edit-mode scenes across Play mode transitions.</summary>
        internal static bool InteractiveEditMode
        {
            get => Unbound.Runtime.EditorSession.InteractiveEditMode;
            set => Unbound.Runtime.EditorSession.InteractiveEditMode = value;
        }

        static long s_SessionGeneration = 1;

        /// <summary>Monotonically increasing generation bumped on Play transitions, domain reloads,
        /// and single-scene replacements so stale MCP object handles are detected deterministically.</summary>
        internal static long SessionGeneration => System.Threading.Volatile.Read(ref s_SessionGeneration);

        internal static void BumpSessionGeneration() => System.Threading.Interlocked.Increment(ref s_SessionGeneration);

        /// <summary>Optional per-transition override for Enter Play Mode Options supplied by
        /// interactive `play_enter`, cleared as soon as the transition begins.</summary>
        internal static EnterPlayModeOptions? PlayModeOptionsOverride;

        internal sealed class EditSceneSnapshotEntry
        {
            internal string Name;
            internal string Path;
            internal int BuildIndex;
            internal bool IsLoaded;
            internal bool IsDirty;
            internal int DirtyID;
            internal bool IsActive;
            internal string SnapshotFile;
            internal bool IsProjectFile;
        }

        internal sealed class EditSceneSnapshotSet
        {
            internal string Directory;
            internal List<EditSceneSnapshotEntry> Entries = new List<EditSceneSnapshotEntry>();
        }

        internal static bool PlayPerfEnabled => Unbound.Runtime.EditorSession.PlayPerfEnabled;
        internal static long PlayPerfNow() => Unbound.Runtime.EditorSession.PlayPerfNow();
        internal static double PlayPerfMs(long startTicks) => Unbound.Runtime.EditorSession.PlayPerfMs(startTicks);
        internal static void PlayPerfLog(string message) => Unbound.Runtime.EditorSession.PlayPerfLog(message);

        static bool s_PlayModeRamCacheEnabled;

        /// <summary>Opt-in in-memory cache of immutable decoded <see cref="YDocument"/> lists for
        /// clean project scenes across interactive Edit/Play transitions. OFF by default to avoid
        /// retaining extra RAM; turning it off immediately releases all cached entries.</summary>
        internal static bool PlayModeRamCacheEnabled
        {
            get => s_PlayModeRamCacheEnabled;
            set
            {
                s_PlayModeRamCacheEnabled = value;
                if (!value) ClearPlayModeRamCache();
            }
        }

        const int MaxPlayModeRamCacheScenes = 8;

        sealed class CachedSceneDocs
        {
            internal long FileLength;
            internal long LastWriteTicksUtc;
            internal string AssembliesHash;
            internal long AssetChangeGeneration;
            internal string NativeValidationToken;
            internal List<YDocument> Documents;
            internal long LastUsedOrder;
        }

        static readonly Dictionary<string, CachedSceneDocs> s_PlayModeDocRamCache =
            new Dictionary<string, CachedSceneDocs>(StringComparer.Ordinal);
        static long s_PlayModeRamCacheClock;

        internal static int PlayModeRamCacheCount => s_PlayModeDocRamCache.Count;

        internal static void ClearPlayModeRamCache()
        {
            if (s_PlayModeDocRamCache.Count > 0)
                s_PlayModeDocRamCache.Clear();
        }

        internal static void InvalidatePlayModeRamCache() => ClearPlayModeRamCache();

        static string CanonicalSceneCacheKey(string pathOrRelative)
        {
            if (string.IsNullOrEmpty(pathOrRelative)) return null;
            string resolved = pathOrRelative;
            if (!Path.IsPathRooted(resolved))
            {
                string root = !string.IsNullOrEmpty(ProjectInfo.ProjectRootPath)
                    ? ProjectInfo.ProjectRootPath
                    : ProjectInfo.ProjectPath;
                if (string.IsNullOrEmpty(root)) return null;
                resolved = Path.Combine(root, resolved.Replace('/', Path.DirectorySeparatorChar));
            }
            try
            {
                string full = Path.GetFullPath(resolved);
                // Map project-view symlinked paths (`<UnboundDir>/View/Assets/...`) onto the
                // canonical `<ProjectRoot>/Assets/...` path so BootEditMode and Play snapshots
                // share one cache key.
                if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath)
                    && !string.IsNullOrEmpty(ProjectInfo.ProjectRootPath))
                {
                    string viewRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProjectInfo.ProjectPath))
                        + Path.DirectorySeparatorChar;
                    string realRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProjectInfo.ProjectRootPath))
                        + Path.DirectorySeparatorChar;
                    if (!string.Equals(viewRoot, realRoot, StringComparison.Ordinal)
                        && full.StartsWith(viewRoot, StringComparison.Ordinal))
                    {
                        string mapped = realRoot + full.Substring(viewRoot.Length);
                        if (File.Exists(mapped)) return mapped;
                    }
                }
                return full;
            }
            catch (Exception)
            {
                return null;
            }
        }

        static bool TryStatSceneFile(string fullPath, out long length, out long lastWriteTicksUtc)
        {
            length = 0;
            lastWriteTicksUtc = 0;
            if (string.IsNullOrEmpty(fullPath)) return false;
            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists) return false;
                length = info.Length;
                lastWriteTicksUtc = info.LastWriteTimeUtc.Ticks;
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        static string TryFetchNativeYamlStamp(string fullPath)
        {
            if (!Native.IsReady || string.IsNullOrEmpty(fullPath)) return null;
            try
            {
                string reply = Native.Call("yaml-docs-stamp",
                    "{\"path\":" + System.Text.Json.JsonSerializer.Serialize(fullPath) + "}");
                using var doc = System.Text.Json.JsonDocument.Parse(reply);
                if (doc.RootElement.TryGetProperty("token", out var tok) && tok.ValueKind == System.Text.Json.JsonValueKind.String)
                    return tok.GetString();
            }
            catch (Exception) { }
            return null;
        }

        static bool IsNativeYamlStampValid(string fullPath, string token)
        {
            if (!Native.IsReady) return true;
            if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(token)) return false;
            try
            {
                string reply = Native.Call("yaml-docs-stamp-valid",
                    "{\"path\":" + System.Text.Json.JsonSerializer.Serialize(fullPath)
                    + ",\"token\":" + System.Text.Json.JsonSerializer.Serialize(token) + "}");
                using var doc = System.Text.Json.JsonDocument.Parse(reply);
                return doc.RootElement.TryGetProperty("valid", out var valid)
                    && valid.ValueKind == System.Text.Json.JsonValueKind.True;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void SeedPlayModeRamCache(string scenePathOrFile, List<YDocument> documents)
        {
            if (!s_PlayModeRamCacheEnabled || documents == null || string.IsNullOrEmpty(scenePathOrFile))
                return;
            string key = CanonicalSceneCacheKey(scenePathOrFile);
            if (key == null || !TryStatSceneFile(key, out long len, out long ticks))
                return;
            string nativeToken = null;
            if (Native.IsReady)
            {
                nativeToken = TryFetchNativeYamlStamp(key);
                if (string.IsNullOrEmpty(nativeToken))
                    return;
            }
            if (s_PlayModeDocRamCache.Count >= MaxPlayModeRamCacheScenes && !s_PlayModeDocRamCache.ContainsKey(key))
            {
                string oldestKey = null;
                long oldestOrder = long.MaxValue;
                foreach (var kv in s_PlayModeDocRamCache)
                {
                    if (kv.Value.LastUsedOrder < oldestOrder)
                    {
                        oldestOrder = kv.Value.LastUsedOrder;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey != null) s_PlayModeDocRamCache.Remove(oldestKey);
            }
            s_PlayModeDocRamCache[key] = new CachedSceneDocs
            {
                FileLength = len,
                LastWriteTicksUtc = ticks,
                AssembliesHash = GameDomain.AllAssembliesContentHash ?? "",
                AssetChangeGeneration = AssetDatabase.AssetChangeGeneration,
                NativeValidationToken = nativeToken,
                Documents = documents,
                LastUsedOrder = ++s_PlayModeRamCacheClock,
            };
        }

        static List<YDocument> LoadSnapshotDocuments(string snapshotFile, bool isProjectFile)
        {
            if (s_PlayModeRamCacheEnabled && isProjectFile && !string.IsNullOrEmpty(snapshotFile))
            {
                string key = CanonicalSceneCacheKey(snapshotFile);
                if (key != null && TryStatSceneFile(key, out long len, out long ticks))
                {
                    string asmHash = GameDomain.AllAssembliesContentHash ?? "";
                    long assetGen = AssetDatabase.AssetChangeGeneration;
                    if (s_PlayModeDocRamCache.TryGetValue(key, out var cached)
                        && cached.FileLength == len
                        && cached.LastWriteTicksUtc == ticks
                        && string.Equals(cached.AssembliesHash, asmHash, StringComparison.Ordinal)
                        && cached.AssetChangeGeneration == assetGen
                        && IsNativeYamlStampValid(key, cached.NativeValidationToken))
                    {
                        cached.LastUsedOrder = ++s_PlayModeRamCacheClock;
                        return cached.Documents;
                    }
                    s_PlayModeDocRamCache.Remove(key);
                    List<YDocument> loaded = Native.IsReady
                        ? Native.LoadDocuments(snapshotFile)
                        : EditStartupDomainReload.ParseYamlDocuments(File.ReadAllText(snapshotFile));
                    SeedPlayModeRamCache(key, loaded);
                    return loaded;
                }
            }
            return Native.IsReady
                ? Native.LoadDocuments(snapshotFile)
                : EditStartupDomainReload.ParseYamlDocuments(File.ReadAllText(snapshotFile));
        }

        static EditSceneSnapshotSet s_InteractivePlaySnapshot;
        static readonly HashSet<GameObject> s_PrePlayDetachedRoots =
            new HashSet<GameObject>(ReferenceEqualityComparer.Instance);

        static string ResolveExistingProjectSceneFile(string scenePath)
        {
            if (string.IsNullOrEmpty(scenePath)) return null;
            string root = !string.IsNullOrEmpty(ProjectInfo.ProjectPath)
                ? ProjectInfo.ProjectPath
                : ProjectInfo.ProjectRootPath;
            if (string.IsNullOrEmpty(root)) return null;
            string full = Path.Combine(root, scenePath.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(full) ? full : null;
        }

        internal static EditSceneSnapshotSet CaptureOpenScenesSnapshot(string subfolder)
        {
            Undo.FlushDirtiness();
            var dir = ProjectInfo.UnboundPath("EditSession", subfolder, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var set = new EditSceneSnapshotSet { Directory = dir };
            int idx = 0;
            try
            {
                foreach (var scene in SceneRegistry.Loaded.ToArray())
                {
                    if (scene == null || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                    string snapshotFile = null;
                    bool isProjectFile = false;
                    if (scene.IsLoaded)
                    {
                        // For clean file-backed scenes, reload directly from the original project
                        // scene file on disk rather than round-tripping through SceneFiles.Write.
                        // This preserves exact original fileIDs, prefab instance overrides, and
                        // baked LightingDataAsset bindings without mutating scene metadata.
                        string existingDiskFile = !scene.IsDirty ? ResolveExistingProjectSceneFile(scene.Path) : null;
                        if (existingDiskFile != null)
                        {
                            snapshotFile = existingDiskFile;
                            isProjectFile = true;
                        }
                        else
                        {
                            PlayPerfLog($"CaptureSnapshot dirty scene='{scene.Name}' path='{scene.Path}' isDirty={scene.IsDirty} dirtyId={scene.DirtyID}");
                            var yaml = SceneFiles.Write(scene);
                            if (yaml == null)
                            {
                                var reason = SceneFiles.LastWriteError ?? $"Failed to serialize open scene '{scene.Name}'.";
                                throw new InvalidOperationException(reason);
                            }
                            snapshotFile = Path.Combine(dir, $"scene_{idx}.unity");
                            File.WriteAllText(snapshotFile, yaml);
                        }
                    }
                    set.Entries.Add(new EditSceneSnapshotEntry
                    {
                        Name = scene.Name ?? "",
                        Path = scene.Path ?? "",
                        BuildIndex = scene.BuildIndex,
                        IsLoaded = scene.IsLoaded,
                        IsDirty = scene.IsDirty,
                        DirtyID = scene.DirtyID,
                        IsActive = ReferenceEquals(scene, SceneRegistry.Active),
                        SnapshotFile = snapshotFile,
                        IsProjectFile = isProjectFile,
                    });
                    idx++;
                }
                return set;
            }
            catch
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        internal static Dictionary<SceneData, IReadOnlyList<GameObject>> RestoreOpenScenesSnapshot(
            EditSceneSnapshotSet snapshot, bool playModeEntry, bool deleteTempFiles)
        {
            long tTotal = PlayPerfNow();
            long tDestroy = PlayPerfNow();
            double msDestroy = 0, msLoadDocs = 0, msBuild = 0, msActivate = 0, msEditSnap = 0;
            var builtRoots = new Dictionary<SceneData, IReadOnlyList<GameObject>>(ReferenceEqualityComparer.Instance);
            try
            {
                foreach (var existing in SceneRegistry.Loaded.ToArray())
                {
                    if (existing == null || SceneRegistry.IsDontDestroyOnLoad(existing)) continue;
                    SceneNavMesh.SceneUnloaded(existing.Handle.Value);
                    RealtimeGI.SceneUnloaded(existing.Handle.Value);
                    foreach (var root in existing.Roots.ToArray())
                    {
                        if (root == null) continue;
                        if (SceneManagerInternal.KeptBySingleLoad(root))
                            SceneRegistry.MoveToScene(root, SceneRegistry.Detached);
                        else
                            Object.DestroyImmediate(root);
                    }
                }
                SceneRegistry.ClearPlayModeScenes();
                LightmapSettings.Reset();
                msDestroy = PlayPerfMs(tDestroy);

                if (snapshot == null || snapshot.Entries.Count == 0)
                {
                    SceneRegistry.EnsureActive();
                    return builtRoots;
                }

                SceneData activeScene = null;
                SceneData firstLoaded = null;
                var restoredDirtyStates = new List<(SceneData Scene, bool IsDirty, int DirtyID)>(snapshot.Entries.Count);
                int loadedIndex = 0;
                foreach (var entry in snapshot.Entries)
                {
                    int buildIndex = !string.IsNullOrEmpty(entry.Path)
                        ? SceneUtility.GetBuildIndexByScenePath(entry.Path)
                        : entry.BuildIndex;
                    var scene = SceneRegistry.Create(entry.Name ?? "", entry.Path ?? "", buildIndex);
                    scene.OpenedInEditor = !playModeEntry;
                    SceneRegistry.Loaded.Add(scene);
                    if (entry.IsLoaded)
                    {
                        scene.LoadingState = playModeEntry ? Scene.LoadingState.Loading : Scene.LoadingState.Loaded;
                        scene.IsLoaded = true;
                        if (!string.IsNullOrEmpty(entry.SnapshotFile) && File.Exists(entry.SnapshotFile))
                        {
                            // Use Native.LoadDocuments when available so PrefabInstance documents
                            // and their property overrides are expanded identically to scene_open.
                            long tLoad = PlayPerfNow();
                            List<YDocument> docs = LoadSnapshotDocuments(entry.SnapshotFile, entry.IsProjectFile);
                            msLoadDocs += PlayPerfMs(tLoad);
                            long tBuild = PlayPerfNow();
                            var file = SceneLoader.BuildPrepared(
                                scene,
                                docs,
                                firstOverride: loadedIndex == 0,
                                capturePrefabBaselines: !playModeEntry && entry.IsProjectFile);
                            msBuild += PlayPerfMs(tBuild);
                            builtRoots[scene] = file.Roots;
                            if (playModeEntry)
                                foreach (var root in file.Roots) root.m_AwaitingSceneAwake = true;
                        }
                        scene.IsDirty = entry.IsDirty;
                        scene.DirtyID = entry.DirtyID;
                        restoredDirtyStates.Add((scene, entry.IsDirty, entry.DirtyID));
                        if (firstLoaded == null) firstLoaded = scene;
                        loadedIndex++;
                    }
                    else
                    {
                        scene.IsLoaded = false;
                        scene.LoadingState = Scene.LoadingState.NotLoaded;
                        scene.IsDirty = entry.IsDirty;
                        scene.DirtyID = entry.DirtyID;
                        restoredDirtyStates.Add((scene, entry.IsDirty, entry.DirtyID));
                    }
                    if (entry.IsActive) activeScene = scene;
                }
                SceneRegistry.Active = activeScene ?? firstLoaded ?? SceneRegistry.EnsureActive();
                // In Edit mode, activate restored roots so Cameras, Lights, Renderers, Canvases,
                // and [ExecuteAlways] scripts are registered and live (matching SceneLoader.LoadPrepared).
                // Re-apply pre-Play dirty flags AFTER activation + Undo flush so [ExecuteAlways]
                // initialization does not falsely mark clean scenes as dirty.
                if (!playModeEntry)
                {
                    long tAct = PlayPerfNow();
                    foreach (var roots in builtRoots.Values)
                        SceneLoader.ActivateRoots(roots);
                    QueuePlayerLoopUpdate();
                    Undo.FlushDirtiness();
                    msActivate = PlayPerfMs(tAct);
                    foreach (var (scene, wasDirty, dirtyId) in restoredDirtyStates)
                    {
                        scene.IsDirty = wasDirty;
                        scene.DirtyID = dirtyId;
                    }
                    long tSnap = PlayPerfNow();
                    if (!InteractiveEditMode)
                    {
                        foreach (var scene in builtRoots.Keys)
                        {
                            if (!scene.IsDirty)
                            {
                                RenderSettings.RefreshBaseline(scene);
                                scene.EditModeSnapshot = CaptureEditModeSnapshot(scene);
                            }
                        }
                    }
                    msEditSnap = PlayPerfMs(tSnap);
                }
                PlayPerfLog($"RestoreSnapshot(play={playModeEntry}) total={PlayPerfMs(tTotal):F1}ms destroy={msDestroy:F1}ms loadDocs={msLoadDocs:F1}ms build={msBuild:F1}ms activate={msActivate:F1}ms editSnap={msEditSnap:F1}ms");
                return builtRoots;
            }
            finally
            {
                if (deleteTempFiles && snapshot != null && !string.IsNullOrEmpty(snapshot.Directory))
                {
                    try { if (Directory.Exists(snapshot.Directory)) Directory.Delete(snapshot.Directory, recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        internal static bool IsPlaying
        {
            get => Unbound.Runtime.EditorSession.IsPlaying;
            set => Unbound.Runtime.EditorSession.IsPlaying = value;
        }

        /// <summary>1: enter Play mode on the next update; -1: leave it.</summary>
        static int s_Request;
        static bool s_SingleSceneOpenedThisEditorUpdate;

        internal static void NoteSingleSceneOpened() => s_SingleSceneOpenedThisEditorUpdate = true;

        // Requests from an update are applied before the next Edit mode update starts.
        internal static void BeginEditModeFrame() => s_SingleSceneOpenedThisEditorUpdate = false;

        internal static bool WillChange => s_Request != 0 || s_EnteringPlayMode || s_LeavingPlayMode;

        /// <summary>Play mode is being left: `isPlaying` is still true and
        /// `isPlayingOrWillChangePlaymode` already false, from ExitingPlayMode until Edit mode
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/unchangedsaves open4.leaving:
        /// Application.quitting sees it false).</summary>
        static bool s_LeavingPlayMode;

        internal static void BeginLeavingPlayMode() => s_LeavingPlayMode = IsPlaying;

        internal static void EndLeavingPlayMode()
        {
            SettingsAssets.RestorePlayTagManager();
            IsPlaying = false;
            s_LeavingPlayMode = false;
            // A Play mode left before its first frame has ended its entry too: Edit mode's
            // animation clocks are not held at the entry's zero step.
            AnimationSystem.EndPlayModeEntry();
            SettingsAssets.RevertPlayModeEdits();
        }

        /// <summary>The editor domain is loading for Play mode: `isPlaying` is still false and
        /// `isPlayingOrWillChangePlaymode` already true, until the runtime initialization starts
        /// (measured: tests/projects/editorcallbacks).</summary>
        static bool s_EnteringPlayMode;
        internal static bool IsEnteringPlayMode => s_EnteringPlayMode;

        internal static void BeginEnteringPlayMode()
        {
            IsPlaying = false;
            s_EnteringPlayMode = true;
            // Entering Play mode answers a request to enter it (one an Edit-mode load made).
            if (s_Request > 0) s_Request = 0;
        }

        /// <summary>Runs what the Editor does in Edit mode before entering Play mode (the start's
        /// import, which Unbound's single editor domain does as Play mode is being entered):
        /// <c>isPlaying</c> and <c>isPlayingOrWillChangePlaymode</c> answer false meanwhile, and a
        /// request to enter Play mode made then is the entry already under way.</summary>
        internal static void AsEditMode(Action action)
        {
            bool playing = IsPlaying, entering = s_EnteringPlayMode;
            IsPlaying = false;
            s_EnteringPlayMode = false;
            try { action(); }
            finally
            {
                IsPlaying = playing;
                s_EnteringPlayMode = entering;
                if (entering && s_Request > 0) s_Request = 0;
            }
        }

        /// <summary>Play mode's build list, fixed as Play mode starts after Edit mode's editor code
        /// has run (a list it set counts): the build settings' scenes and the open ones, which take
        /// their indices in it (tests/projects/scenesave build-index-play start.*).</summary>
        internal static void FixPlayModeBuildList(EditorSceneManager.PreparedSceneSetup[] preparedReload = null)
        {
            var open = new List<string>();
            if (preparedReload is { Length: > 0 })
            {
                foreach (var entry in preparedReload)
                    if (!string.IsNullOrEmpty(entry.Setup?.path)) open.Add(entry.Setup.path);
            }
            else
            {
                foreach (var scene in SceneManagerInternal.Listed())
                    if (scene.IsLoaded && scene.LoadKey == null) open.Add(scene.Path);
            }
            EditorBuildSettings.BeginPlayModeList(open);
            EditorBuildSettings.RefreshOpenSceneIndices();
        }

        internal static void FixDirectPlayBuildList() => FixPlayModeBuildList(s_DirectPlayPreparedReload);

        internal static void EndEnteringPlayMode(bool entered = true)
        {
            s_EnteringPlayMode = false;
            IsPlaying = entered;
            if (!entered) AnimationSystem.EndPlayModeEntry();
        }

        internal static void Request(bool play)
        {
            // A request to enter Play mode while entering it is ignored: nothing stays pending
            // (matches the Unity 6000.0.71f1 Editor, tests/projects/toolapis playRequest.seen).
            if (play && s_EnteringPlayMode) return;
            if (play == IsPlaying)
            {
                s_Request = 0;
                return;
            }
            if (!play && !StartedInEditMode && !VirtualPlayerActivation.SynchronizesPlayMode)
            {
                // Play mode is the whole session: leaving it ends the session.
                PlayerLoopDriver.RequestQuit(0);
                return;
            }
            s_Request = play ? 1 : -1;
        }

        /// <summary>Applies a requested change, at the start of a frame (the Editor applies it
        /// after the update that asked).</summary>
        internal static void ApplyRequest()
        {
            int request = s_Request;
            s_Request = 0;
            if (request > 0 && !IsPlaying) EnterPlayMode();
            else if (request < 0 && IsPlaying) ExitPlayMode();
        }

        /// <summary>Edit mode's end as Play mode is entered: the open scenes as the Editor's views
        /// drew them (their drawn materials validated, MaterialValidation.ValidateDrawnBeforePlay),
        /// then ExitingEditMode.</summary>
        internal static void LeaveEditModeForPlay()
        {
            foreach (var scene in SceneRegistry.Loaded.ToArray()) MaterialValidation.ValidateDrawnBeforePlay(scene);
            EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.ExitingEditMode);
        }

        static SceneSetup[] s_VirtualPlayerEditScenes;
        // Kept scenes can play with unsaved edits. A Stop that reloads from disk cannot restore them.
        static string s_VirtualPlayerRestoreProblem;
        static EditorSceneManager.PreparedSceneSetup[] s_DirectPlayPreparedReload;
        static SceneData s_DirectPlayPreparedFirstScene;
        static bool s_ForceKeepStartSceneForPlay;

        internal static void RememberInitialVirtualPlayerEditScenes()
        {
            if (VirtualPlayerActivation.SynchronizesPlayMode)
                RememberVirtualPlayerEditScenes();
        }

        internal static void ClearVirtualPlayerEditScenes()
        {
            s_VirtualPlayerEditScenes = null;
            s_VirtualPlayerRestoreProblem = null;
            s_DirectPlayPreparedReload = null;
            s_DirectPlayPreparedFirstScene = null;
            s_ForceKeepStartSceneForPlay = false;
        }

        static Dictionary<string, EditorSceneManager.PreparedSceneSetup> BuildPreparedReuseMap(EditorSceneManager.PreparedSceneSetup[] prepared)
        {
            if (prepared is not { Length: > 0 }) return null;
            var reuse = new Dictionary<string, EditorSceneManager.PreparedSceneSetup>(StringComparer.Ordinal);
            foreach (var item in prepared)
                if (item.HasDocuments && !string.IsNullOrEmpty(item.Setup.path))
                    reuse[item.Setup.path] = item;
            return reuse;
        }

        internal static bool CanStartDirectPlayFromEditMode(out string problem, out EditorSceneManager.PreparedSceneSetup[] prepared,
            EditorSceneManager.PreparedSceneSetup[] previousPrepared = null)
        {
            prepared = null;
            problem = null;
            if (!VirtualPlayerActivation.SynchronizesPlayMode || KeepsScenesForPlay) return true;
            Undo.FlushDirtiness();
            var initialSetup = EditorSceneManager.GetSceneManagerSetup();
            var reuse = BuildPreparedReuseMap(previousPrepared);
            if ((VirtualPlayerUnsavedSetupProblem(initialSetup) is { } editProblem)
                || !EditorSceneManager.TryPrepareSceneSetup(initialSetup, out prepared, out editProblem, reuse, allowMissingReuse: false))
            {
                problem = editProblem;
                s_EditModeStartRoots = null;
                ClearVirtualPlayerEditScenes();
                return false;
            }
            return true;
        }

        internal static bool TakeDirectPlayReload(out EditorSceneManager.PreparedSceneSetup[] prepared, out SceneData firstScene)
        {
            prepared = s_DirectPlayPreparedReload;
            firstScene = s_DirectPlayPreparedFirstScene;
            s_DirectPlayPreparedReload = null;
            s_DirectPlayPreparedFirstScene = null;
            return prepared != null;
        }

        static void RememberVirtualPlayerEditScenes()
        {
            Undo.FlushDirtiness();
            s_VirtualPlayerEditScenes = EditorSceneManager.GetSceneManagerSetup();
            s_VirtualPlayerRestoreProblem = VirtualPlayerEditSetupProblem(s_VirtualPlayerEditScenes);
        }

        static string VirtualPlayerUnsavedSetupProblem(SceneSetup[] setup)
        {
            foreach (var scene in SceneRegistry.Loaded)
                if (scene.IsDirty || (string.IsNullOrEmpty(scene.Path) && scene.Roots.Count != 0))
                    return "Save the open Edit-mode scenes to use virtual-player scene restoration.";
            foreach (var scene in setup)
                if (!scene.isLoaded && !string.IsNullOrEmpty(scene.path))
                    return $"Load or close '{scene.path}' to use virtual-player scene restoration.";
            return null;
        }

        static string VirtualPlayerEditSetupProblem(SceneSetup[] setup) =>
            VirtualPlayerUnsavedSetupProblem(setup) ?? MissingVirtualPlayerScene(setup);

        static string MissingVirtualPlayerScene(SceneSetup[] setup)
        {
            foreach (var scene in setup)
                if (!string.IsNullOrEmpty(scene.path) && !File.Exists(Path.Combine(ProjectInfo.ProjectPath, scene.path)))
                    return $"Virtual-player scene restoration requires the saved scene '{scene.path}'.";
            return null;
        }

        static void EnterPlayMode()
        {
            if (InteractiveEditMode)
            {
                EnterInteractivePlayMode();
                return;
            }
            s_DirectPlayPreparedReload = null;
            s_DirectPlayPreparedFirstScene = null;
            bool synchronize = VirtualPlayerActivation.SynchronizesPlayMode;
            EditorSceneManager.PreparedSceneSetup[] preparedInitial = null;
            if (synchronize && !KeepsScenesForPlay)
            {
                Undo.FlushDirtiness();
                var initialSetup = EditorSceneManager.GetSceneManagerSetup();
                if ((VirtualPlayerUnsavedSetupProblem(initialSetup) is { } editProblem)
                    || !EditorSceneManager.TryPrepareSceneSetup(initialSetup, out preparedInitial, out editProblem))
                {
                    Debug.LogWarning(editProblem);
                    return;
                }
            }
            Application.Internal_PlayModeStarting();
            // As Direct Play enters it with the domain kept (EditorInitialization.LoadForPlayMode):
            // isPlaying false and isPlayingOrWillChangePlaymode true from here, Play mode's atlases
            // packed, ExitingEditMode, [InitializeOnEnterPlayMode] in Edit mode (matches the Unity
            // 6000.0.71f1 Editor, tests/projects/editorcallbacks: willPlay true, playing false), then,
            // with the options keeping the scenes, their objects stop in Edit mode
            // (tests/projects/scenereloadoff both.events: the probe enters Play mode from Edit mode).
            BeginEnteringPlayMode();
            bool keep;
            List<(SceneData Scene, List<YDocument> Documents)> reloads = null;
            EditorSceneManager.PreparedSceneSetup[] preparedReload = null;
            SceneData preparedFirstScene = null;
            try
            {
                UnityEngine.U2D.SpriteAtlasPacking.PackV1ForPlayMode();
                LeaveEditModeForPlay();
                EditorInitialization.EnterPlayModeMethodsKeepingTheDomain();
                keep = KeepsScenesForPlay;
                if (synchronize) RememberVirtualPlayerEditScenes();
                if (keep) StopOpenScenesForPlay();
                else if (synchronize)
                {
                    if (TryPrepareReloadFromEditScenes(s_VirtualPlayerEditScenes, preparedInitial, out preparedReload, out var fallbackProblem))
                    {
                        if (preparedReload.Length > 0)
                        {
                            foreach (var scene in SceneRegistry.Loaded.ToArray()) DestroyRootsForReload(scene.Roots);
                            SceneRegistry.ClearPlayModeScenes();
                            preparedFirstScene = PrepareFirstPlayScene(preparedReload[0].Setup.path);
                        }
                    }
                    else
                    {
                        // ExitingEditMode already notified subscribers (including virtual-player sync);
                        // keep the live scene objects instead of discarding edits or splitting Play state.
                        if (!string.IsNullOrEmpty(fallbackProblem)) Debug.LogWarning(fallbackProblem);
                        keep = true;
                        StopOpenScenesForPlay();
                    }
                }
                else if (ReloadsOpenScenesForPlay) reloads = PrepareOpenSceneReloads();
            }
            finally { EndEnteringPlayMode(); }
            FixPlayModeBuildList(preparedReload);
            Time.ResetForPlayMode();
            Dictionary<SceneData, IReadOnlyList<GameObject>> reloadedRoots = null;
            try
            {
                RuntimeInitializers.Run(RuntimeInitializeLoadType.SubsystemRegistration);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterAssembliesLoaded);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSplashScreen);
                if (preparedReload is { Length: > 0 })
                    EditorSceneManager.OpenPreparedSceneSetup(preparedReload, playModeEntry: true, firstPrepared: preparedFirstScene);
                else
                {
                    if (reloads != null)
                    {
                        reloadedRoots = new Dictionary<SceneData, IReadOnlyList<GameObject>>(ReferenceEqualityComparer.Instance);
                        var toBuild = new List<(SceneData Scene, List<YDocument> Documents)>(reloads.Count);
                        foreach (var entry in reloads)
                        {
                            if (entry.Scene.IsLoaded && SceneRegistry.Loaded.Contains(entry.Scene))
                                toBuild.Add(entry);
                        }
                        // When this batch rebuilds every currently loaded non-DDOL scene, scene 0
                        // resets baked lighting/LightProbes/DynamicGI/RealtimeGI once and later
                        // scenes add onto it (SceneRegistry.Loaded still lists all open scenes).
                        bool fullBatch = toBuild.Count > 0;
                        if (fullBatch)
                        {
                            var buildSet = new HashSet<SceneData>(ReferenceEqualityComparer.Instance);
                            foreach (var entry in toBuild) buildSet.Add(entry.Scene);
                            foreach (var s in SceneRegistry.Loaded)
                                if (!SceneRegistry.IsDontDestroyOnLoad(s) && s.IsLoaded && !buildSet.Contains(s))
                                {
                                    fullBatch = false;
                                    break;
                                }
                        }
                        for (int i = 0; i < toBuild.Count; i++)
                        {
                            var (scene, documents) = toBuild[i];
                            scene.LoadingState = Scene.LoadingState.Loading;
                            bool? firstOverride = fullBatch ? (i == 0) : (bool?)null;
                            var file = SceneLoader.BuildPrepared(scene, documents, firstOverride, capturePrefabBaselines: false);
                            reloadedRoots[scene] = file.Roots;
                            foreach (var root in file.Roots) root.m_AwaitingSceneAwake = true;
                        }
                    }
                    try { RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad); }
                    finally
                    {
                        if (reloadedRoots != null)
                            foreach (var roots in reloadedRoots.Values)
                                foreach (var root in roots) root.m_AwaitingSceneAwake = false;
                    }
                    PlayOpenScenes(reloaded: !keep, reloadedRoots);
                }
            }
            finally
            {
                if (reloadedRoots != null)
                {
                    foreach (var roots in reloadedRoots.Values)
                        foreach (var root in roots) root.m_AwaitingSceneAwake = false;
                    foreach (var scene in reloadedRoots.Keys)
                        if (SceneRegistry.Loaded.Contains(scene) && scene.LoadingState == Scene.LoadingState.Loading)
                            scene.LoadingState = Scene.LoadingState.Loaded;
                }
            }
            PlayerLoopDriver.SendPlayModeStart();
            RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterSceneLoad);
            ActiveEditorTracker.MarkAllDirtyForPlayMode();
            PlayerLoopDriver.RestartPlayMode(s_SingleSceneOpenedThisEditorUpdate);
        }

        static bool TryPrepareReloadFromEditScenes(SceneSetup[] currentSetup, EditorSceneManager.PreparedSceneSetup[] preparedInitial,
            out EditorSceneManager.PreparedSceneSetup[] preparedReload, out string problem)
        {
            var reuse = BuildPreparedReuseMap(preparedInitial);
            problem = VirtualPlayerUnsavedSetupProblem(currentSetup);
            if (problem != null)
            {
                preparedReload = null;
                return false;
            }
            return EditorSceneManager.TryPrepareSceneSetup(currentSetup, out preparedReload, out problem, reuse, allowMissingReuse: true);
        }

        static SceneData PrepareFirstPlayScene(string path) =>
            !string.IsNullOrEmpty(path)
                ? SceneManagerInternal.PreparePlayModeScene(path)
                : SceneManagerInternal.PrepareUntitledPlayModeScene();

        /// <summary>Enter Play Mode Options keep the open scenes for Play mode (Reload Scene
        /// disabled).</summary>
        internal static bool KeepsScenesForPlay => Compat.EnterPlayModeEditStartMeasured
            && (EditorSettings.ActiveEnterPlayModeOptions & EnterPlayModeOptions.DisableSceneReload) != 0;

        /// <summary>Direct Play opens its start scene in Edit mode first, as the Editor has it open
        /// before entering Play mode (its [ExecuteAlways] and [ExecuteInEditMode] scripts awake
        /// there), when the options keep for Play mode what that Edit mode did: the domain (Reload
        /// Domain disabled) or the scene's objects (Reload Scene disabled). With both reloads on the
        /// Editor discards that domain and those objects before Play mode starts, and the start
        /// scene loads in Play mode only (a recorded residual of tests/projects/scenereloadoff).</summary>
        internal static bool OpensStartSceneInEditMode => Compat.EnterPlayModeEditStartMeasured
            && (EditorSettings.ActiveEnterPlayModeOptions & (EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload)) != 0;

        /// <summary>The roots the Edit-mode open of the start scene added, until Play mode takes
        /// them over (scene kept) or destroys them (scene reloaded).</summary>
        static List<GameObject> s_EditModeStartRoots;

        /// <summary>Opens Direct Play's start scene in Edit mode (<see cref="OpensStartSceneInEditMode"/>),
        /// once the editor domain has loaded and before ExitingEditMode.</summary>
        internal static void OpenStartSceneInEditMode(SceneData scene)
        {
            if (scene == null || !OpensStartSceneInEditMode) return;
            s_EditModeStartRoots = SceneManagerInternal.OpenStartSceneInEditMode(scene);
        }

        /// <summary>Whether Direct Play's start scene plays as Edit mode left it: opened in Edit
        /// mode and kept (<see cref="KeepsScenesForPlay"/>); then it is not loaded again.</summary>
        internal static bool PlaysStartSceneAsOpened => s_ForceKeepStartSceneForPlay || (s_EditModeStartRoots != null && KeepsScenesForPlay);

        /// <summary>The Edit-mode start's end, after ExitingEditMode and the domain's
        /// [InitializeOnEnterPlayMode] methods (when the domain is kept; matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/scenereloadoff), still in Edit mode: with the scene
        /// kept its objects stop (<see cref="StopOpenScenesForPlay"/>); with the scene reloaded the
        /// objects the open made are destroyed, before the reload loads the file in Play mode.</summary>
        internal static void EndEditModeStart(SceneData startScene = null, EditorSceneManager.PreparedSceneSetup[] preparedInitial = null)
        {
            s_ForceKeepStartSceneForPlay = false;
            s_DirectPlayPreparedReload = null;
            s_DirectPlayPreparedFirstScene = null;
            if (KeepsScenesForPlay)
            {
                if (s_EditModeStartRoots != null) StopOpenScenesForPlay();
                return;
            }
            var currentSetup = EditorSceneManager.GetSceneManagerSetup();
            bool hasExtraOrChangedScenes = startScene != null
                && (currentSetup.Length > 1
                    || (currentSetup.Length == 1 && !string.Equals(currentSetup[0].path, startScene.Path, StringComparison.Ordinal)));
            if (VirtualPlayerActivation.SynchronizesPlayMode && s_VirtualPlayerEditScenes != null)
            {
                if (!TryPrepareReloadFromEditScenes(s_VirtualPlayerEditScenes, preparedInitial, out var preparedReload, out var fallbackProblem))
                {
                    if (!string.IsNullOrEmpty(fallbackProblem)) Debug.LogWarning(fallbackProblem);
                    if (s_EditModeStartRoots != null)
                    {
                        s_ForceKeepStartSceneForPlay = true;
                        StopOpenScenesForPlay();
                    }
                    else if (preparedInitial is { Length: > 0 })
                    {
                        s_VirtualPlayerEditScenes = Array.ConvertAll(preparedInitial, item => item.Setup);
                        s_VirtualPlayerRestoreProblem = null;
                        StageDirectPlayReload(startScene, preparedInitial);
                    }
                    return;
                }
                if (preparedReload is { Length: > 0 })
                {
                    StageDirectPlayReload(startScene, preparedReload);
                    return;
                }
            }
            else if (hasExtraOrChangedScenes)
            {
                if (EditorSceneManager.TryPrepareSceneSetup(currentSetup, out var plainReload, out var plainProblem))
                {
                    if (plainReload is { Length: > 0 })
                    {
                        StageDirectPlayReload(startScene, plainReload);
                        return;
                    }
                }
                else if (!string.IsNullOrEmpty(plainProblem))
                {
                    Debug.LogWarning(plainProblem);
                }
            }
            var roots = s_EditModeStartRoots;
            if (roots == null) return;
            s_EditModeStartRoots = null;
            DestroyRootsForReload(roots);
        }

        static void StageDirectPlayReload(SceneData startScene, EditorSceneManager.PreparedSceneSetup[] reload)
        {
            s_EditModeStartRoots = null;
            foreach (var scene in SceneRegistry.Loaded.ToArray()) DestroyRootsForReload(scene.Roots);
            if (startScene != null
                && SceneRegistry.Get(startScene.Handle) == startScene
                && SceneRegistry.Loaded.Contains(startScene)
                && string.Equals(reload[0].Setup.path, startScene.Path, StringComparison.Ordinal))
            {
                foreach (var scene in SceneRegistry.Loaded.ToArray())
                    if (scene != startScene) SceneRegistry.Forget(scene);
                startScene.IsDirty = false;
                SceneRegistry.Active = startScene;
                s_DirectPlayPreparedFirstScene = startScene;
            }
            else
            {
                SceneRegistry.ClearPlayModeScenes();
                s_DirectPlayPreparedFirstScene = PrepareFirstPlayScene(reload[0].Setup.path);
            }
            s_DirectPlayPreparedReload = reload;
        }

        static void DestroyRootsForReload(List<GameObject> roots)
        {
            // Single load moves the held DontSaveInEditor roots out of the previous scene.
            foreach (var root in roots.ToArray())
                if (root != null)
                {
                    if (SceneManagerInternal.KeptBySingleLoad(root)) SceneRegistry.MoveToScene(root, SceneRegistry.Detached);
                    else Object.DestroyImmediate(root);
                }
        }

        /// <summary>The components of the open scenes' active objects, in hierarchy order.</summary>
        static List<Component> OpenSceneComponents()
        {
            var components = new List<Component>();
            foreach (var scene in SceneRegistry.Loaded.ToArray())
                foreach (var root in scene.Roots.ToArray())
                    if (root != null) Collect(root.m_Transform, components);
            return components;
        }

        /// <summary>Entering Play mode with the open scenes kept: in Edit mode their enabled scripts
        /// get OnDisable (matches the Unity 6000.0.71f1 Editor, tests/projects/scenereloadoff: after
        /// ExitingEditMode, then OnEnable on the same instances in Play mode and no second Awake).
        /// Their engine components stop too, so that Play mode starts them as a loaded scene's
        /// (Play On Awake, for one); that part is Unbound's mechanism, not measured.</summary>
        internal static void StopOpenScenesForPlay() => Lifecycle.Deactivate(OpenSceneComponents());

        /// <summary>Whether entering Play mode from Edit mode should cleanly reload unmodified
        /// file-backed open scenes (gated on the measured scene-file ID family and Reload Scene
        /// enabled).</summary>
        static bool ReloadsOpenScenesForPlay => Compat.SceneFileInstanceIdsMeasured
            && (EditorSettings.ActiveEnterPlayModeOptions & EnterPlayModeOptions.DisableSceneReload) == 0;

        /// <summary>The class id of a scene's RenderSettings document.</summary>
        const int RenderSettingsClassId = 104;

        static readonly Dictionary<Type, FieldInfo[]> s_SnapshotFields = new Dictionary<Type, FieldInfo[]>();
        static readonly Dictionary<Object, long> s_EmptyIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);

        static string SnapshotObjectRef(Object o) => o is null ? "{fileID: 0}" : o.m_Destroyed ? $"{{destroyed:{o.m_InstanceID}}}" : $"{{id:{o.m_InstanceID}}}";

        static bool IsEngineInternalType(Type type)
        {
            if (type == typeof(ObjectRef) || type == typeof(ConstraintData)) return false;
            var ns = type.Namespace;
            if (ns == null) return false;
            return ns == "Unbound" || ns.StartsWith("Unbound.", StringComparison.Ordinal)
                || ns == "System.Threading" || ns.StartsWith("System.Threading.", StringComparison.Ordinal);
        }

        static FieldInfo[] SnapshotFields(Type type)
        {
            lock (s_SnapshotFields)
            {
                if (s_SnapshotFields.TryGetValue(type, out var cached)) return cached;
            }
            var fields = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Array.Sort(declared, (a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var f in declared)
                    if (!SkipSnapshotField(t, f)) fields.Add(f);
            }
            var result = fields.ToArray();
            lock (s_SnapshotFields) s_SnapshotFields[type] = result;
            return result;
        }

        static bool SkipSnapshotField(Type declaring, FieldInfo field)
        {
            var ft = field.FieldType;
            if (ft.IsPointer || ft.IsByRefLike || IsEngineInternalType(ft)) return true;
            // The Object header, Behaviour.m_Enabled and the Renderer/Collider base data are fed
            // explicitly (FeedComponent).
            if (declaring == typeof(Object) || declaring == typeof(Component) || declaring == typeof(Behaviour)
                || declaring == typeof(Renderer) || declaring == typeof(Collider))
                return true;
            if (declaring == typeof(ConstraintData) && (field.Name == "m_CaptureRest" || field.Name == "Owner"))
                return true;
            if (declaring == typeof(UnityEngine.Tilemaps.Tilemap.Cell)
                && (field.Name == nameof(UnityEngine.Tilemaps.Tilemap.Cell.Instantiated)
                    || field.Name == nameof(UnityEngine.Tilemaps.Tilemap.Cell.Frame)
                    || field.Name == nameof(UnityEngine.Tilemaps.Tilemap.Cell.AnimationTime)))
                return true;
            if (EditorHooks.IsEngineOrEditorAssembly(declaring.Assembly))
            {
                if (typeof(Delegate).IsAssignableFrom(ft) || ft == typeof(IntPtr) || ft == typeof(UIntPtr)) return true;
                if (field.Name == "m_Registered" || field.Name.EndsWith("Dirty", StringComparison.Ordinal) || field.Name.StartsWith("m_Cached", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        static readonly Dictionary<Type, FieldInfo[]> s_ReadStateFields = new Dictionary<Type, FieldInfo[]>();
        static readonly Dictionary<ushort, System.Reflection.Emit.OpCode> s_OpCodes = OpCodeTable();

        static Dictionary<ushort, System.Reflection.Emit.OpCode> OpCodeTable()
        {
            var table = new Dictionary<ushort, System.Reflection.Emit.OpCode>();
            foreach (var f in typeof(System.Reflection.Emit.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var op = (System.Reflection.Emit.OpCode)f.GetValue(null);
                table[unchecked((ushort)op.Value)] = op;
            }
            return table;
        }

        /// <summary>The state of an engine component Unbound reads but does not write
        /// (<see cref="SceneFiles.Writable"/> is false): the fields its
        /// <see cref="Component.ReadSerialized"/> assigns, which is what a reload from the file
        /// restores. Assigned means stored, used by reference, or (an owned data object: a module,
        /// a list) filled in place, by the reader itself, the reading helpers and compiler-made
        /// local functions it calls or hands on (<c>Read*</c>, <c>&lt;...&gt;</c>) and the property
        /// setters it calls (their own stores only). A field the reader does not set (a runtime
        /// cache, a native handle, per-frame render state) is no state a reload restores, and
        /// neither is one it only resets: a constant stored on every path of the read (a start-up
        /// flag), a fresh zeroed array never filled by the reader (a burst-cycle buffer), a value
        /// copied or negated from another instance field on every path (a playback clock or
        /// derived flag), or the field's own value stepped by a constant (a version counter). A
        /// constant stored on some paths only (a flag the file selects) is read state.</summary>
        internal static FieldInfo[] ReadStateFields(Type type)
        {
            lock (s_ReadStateFields)
                if (s_ReadStateFields.TryGetValue(type, out var cached)) return cached;
            var assigned = new HashSet<FieldInfo>();
            var reader = type.GetMethod(nameof(Component.ReadSerialized), BindingFlags.Instance | BindingFlags.NonPublic,
                null, new[] { typeof(YNode), typeof(IReferenceResolver) }, null);
            if (reader != null) WalkReader(type, reader, true, false, assigned, new HashSet<(MethodBase, bool)>());
            var fields = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Array.Sort(declared, (a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var f in declared)
                    if (assigned.Contains(f) && !SkipSnapshotField(t, f)) fields.Add(f);
            }
            var result = fields.ToArray();
            lock (s_ReadStateFields) s_ReadStateFields[type] = result;
            return result;
        }

        /// <summary>Whether a method of <paramref name="declaring"/> works on a <paramref name="type"/>
        /// instance: declared in its class hierarchy or nested in it (compiler-made closures).</summary>
        static bool OfHierarchy(Type declaring, Type type)
        {
            for (var d = declaring; d != null; d = d.DeclaringType)
                if (d.IsAssignableFrom(type)) return true;
            return false;
        }

        /// <summary>Collects the fields <paramref name="method"/> assigns on a <paramref name="type"/>
        /// instance. <paramref name="conditional"/>: the method runs on some paths of the read only,
        /// so a constant it stores depends on what was read.</summary>
        static void WalkReader(Type type, MethodBase method, bool follow, bool conditional, HashSet<FieldInfo> assigned, HashSet<(MethodBase, bool)> seen)
        {
            if (!seen.Add((method, conditional))) return;
            var body = method.GetMethodBody();
            var il = body?.GetILAsByteArray();
            if (il == null) return;
            var everyPath = conditional ? s_NoOffsets : EveryPathOffsets(il);
            var module = method.Module;
            var typeArgs = method.DeclaringType != null && method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
            var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
            // The four instructions before the current one (and the instance field of each field
            // instruction), to tell what was read from a constant every read stores (a start-up
            // flag), a fresh zeroed array never filled by the reader, a value copied or negated
            // from another instance field on every path, and the field's own value stepped by a
            // constant (a version counter). A value that merges branches (a conditional expression)
            // is no single constant, and a constant stored on some paths only depends on what was
            // read.
            var joins = BranchTargets(il);
            var previous = new System.Reflection.Emit.OpCode[4];
            var previousField = new FieldInfo[4];
            var previousJoin = new bool[4];
            FieldInfo addressed = null;
            FieldInfo ownedLoaded = null;
            for (int pos = 0; pos < il.Length;)
            {
                int offset = pos;
                bool join = joins.Contains(pos);
                var op = NextInstruction(il, ref pos, out int token);
                // A field whose address is taken is assigned, unless only to reset it (initobj).
                if (addressed != null && op != System.Reflection.Emit.OpCodes.Initobj) assigned.Add(addressed);
                addressed = null;
                // An owned data field loaded only to call Clear() is a reader reset, not read state.
                if (ownedLoaded != null)
                {
                    bool clearOnly = (op == System.Reflection.Emit.OpCodes.Call || op == System.Reflection.Emit.OpCodes.Callvirt)
                        && module.ResolveMethod(token, typeArgs, methodArgs) is MethodBase clearMethod
                        && clearMethod.Name == "Clear" && clearMethod.GetParameters().Length == 0;
                    if (!clearOnly) assigned.Add(ownedLoaded);
                    ownedLoaded = null;
                }
                FieldInfo ownField = null;
                if (op.OperandType == System.Reflection.Emit.OperandType.InlineField)
                {
                    var field = module.ResolveField(token, typeArgs, methodArgs);
                    if (!field.IsStatic && field.DeclaringType.IsAssignableFrom(type))
                    {
                        ownField = field;
                        if (op == System.Reflection.Emit.OpCodes.Stfld)
                        {
                            bool onEveryPath = !join && everyPath.Contains(offset);
                            bool constant = onEveryPath && IsConstant(previous[0]);
                            bool stepped = !join && !previousJoin[0] && !previousJoin[1]
                                && (previous[0] == System.Reflection.Emit.OpCodes.Add || previous[0] == System.Reflection.Emit.OpCodes.Sub)
                                && IsConstant(previous[1]) && previous[2] == System.Reflection.Emit.OpCodes.Ldfld && previousField[2] == field;
                            bool zeroArray = !join && previous[0] == System.Reflection.Emit.OpCodes.Newarr;
                            bool derived = onEveryPath && (
                                (!previousJoin[0] && previous[0] == System.Reflection.Emit.OpCodes.Ldfld
                                    && previousField[0] != null && previousField[0] != field
                                    && previous[1] == System.Reflection.Emit.OpCodes.Ldarg_0)
                                || (!previousJoin[0] && !previousJoin[1] && !previousJoin[2]
                                    && previous[0] == System.Reflection.Emit.OpCodes.Ceq
                                    && previous[1] == System.Reflection.Emit.OpCodes.Ldc_I4_0
                                    && previous[2] == System.Reflection.Emit.OpCodes.Ldfld
                                    && previousField[2] != null && previousField[2] != field
                                    && previous[3] == System.Reflection.Emit.OpCodes.Ldarg_0));
                            if (!constant && !stepped && !zeroArray && !derived) assigned.Add(field);
                        }
                        else if (op == System.Reflection.Emit.OpCodes.Ldflda)
                            addressed = field;
                        else if (op == System.Reflection.Emit.OpCodes.Ldfld && OwnedData(field.FieldType))
                            ownedLoaded = field;
                    }
                }
                else if (op == System.Reflection.Emit.OpCodes.Call || op == System.Reflection.Emit.OpCodes.Callvirt
                    || op == System.Reflection.Emit.OpCodes.Ldftn)
                {
                    // Ldftn: a compiler-made function the reader hands on (a deferred reference
                    // resolution) runs as part of the read.
                    var callee = module.ResolveMethod(token, typeArgs, methodArgs);
                    if (callee.DeclaringType != null && OfHierarchy(callee.DeclaringType, type))
                    {
                        bool calleeConditional = op == System.Reflection.Emit.OpCodes.Ldftn || !everyPath.Contains(offset);
                        if (follow && (callee.Name.StartsWith("Read", StringComparison.Ordinal) || callee.Name.Contains('<')))
                            WalkReader(type, callee, true, calleeConditional, assigned, seen);
                        else if (callee.IsSpecialName && callee.Name.StartsWith("set_", StringComparison.Ordinal))
                            WalkReader(type, callee, false, calleeConditional, assigned, seen);
                    }
                }
                previous[3] = previous[2]; previousField[3] = previousField[2]; previousJoin[3] = previousJoin[2];
                previous[2] = previous[1]; previousField[2] = previousField[1]; previousJoin[2] = previousJoin[1];
                previous[1] = previous[0]; previousField[1] = previousField[0]; previousJoin[1] = previousJoin[0];
                previous[0] = op; previousField[0] = ownField; previousJoin[0] = join;
            }
            if (addressed != null) assigned.Add(addressed);
            if (ownedLoaded != null) assigned.Add(ownedLoaded);
        }

        /// <summary>Decodes the instruction at <paramref name="pos"/> and moves past it;
        /// <paramref name="operand"/> is its 4-byte operand (a token or branch offset), else 0.</summary>
        static System.Reflection.Emit.OpCode NextInstruction(byte[] il, ref int pos, out int operand)
        {
            ushort code = il[pos++];
            if (code == 0xFE) code = (ushort)(0xFE00 | il[pos++]);
            var op = s_OpCodes[code];
            operand = 0;
            switch (op.OperandType)
            {
                case System.Reflection.Emit.OperandType.InlineNone: break;
                case System.Reflection.Emit.OperandType.ShortInlineBrTarget:
                case System.Reflection.Emit.OperandType.ShortInlineI:
                case System.Reflection.Emit.OperandType.ShortInlineVar: operand = (sbyte)il[pos]; pos += 1; break;
                case System.Reflection.Emit.OperandType.InlineVar: pos += 2; break;
                case System.Reflection.Emit.OperandType.InlineI8:
                case System.Reflection.Emit.OperandType.InlineR: pos += 8; break;
                case System.Reflection.Emit.OperandType.InlineSwitch: operand = BitConverter.ToInt32(il, pos); pos += 4 + 4 * operand; break;
                default: operand = BitConverter.ToInt32(il, pos); pos += 4; break;
            }
            return op;
        }

        static readonly HashSet<int> s_NoOffsets = new HashSet<int>();

        /// <summary>The offsets of the instructions of a method body that run on every path from
        /// its start to a return. Only normal flow counts: a protected block is left through its
        /// leave, so exception handlers (finally blocks included) run on no such path.</summary>
        static HashSet<int> EveryPathOffsets(byte[] il)
        {
            var every = new HashSet<int>();
            var joins = BranchTargets(il);
            var offsets = new List<int>();
            var ops = new List<System.Reflection.Emit.OpCode>();
            var ends = new List<int>();
            var blockStarts = new List<int>();
            var blockOf = new Dictionary<int, int>();
            for (int pos = 0; pos < il.Length;)
            {
                if (offsets.Count == 0 || joins.Contains(pos) || EndsBlock(ops[ops.Count - 1])) blockStarts.Add(offsets.Count);
                blockOf[pos] = blockStarts.Count - 1;
                offsets.Add(pos);
                ops.Add(NextInstruction(il, ref pos, out _));
                ends.Add(pos);
            }
            int blocks = blockStarts.Count;
            var successors = new List<int>[blocks];
            var exits = new bool[blocks];
            for (int b = 0; b < blocks; b++)
            {
                successors[b] = new List<int>();
                int last = (b + 1 < blocks ? blockStarts[b + 1] : offsets.Count) - 1;
                var op = ops[last];
                int start = offsets[last], end = ends[last];
                if (op == System.Reflection.Emit.OpCodes.Ret) { exits[b] = true; continue; }
                if (op == System.Reflection.Emit.OpCodes.Throw || op == System.Reflection.Emit.OpCodes.Rethrow) continue;
                if (op.OperandType == System.Reflection.Emit.OperandType.ShortInlineBrTarget)
                    successors[b].Add(blockOf[end + (sbyte)il[end - 1]]);
                else if (op.OperandType == System.Reflection.Emit.OperandType.InlineBrTarget)
                    successors[b].Add(blockOf[end + BitConverter.ToInt32(il, end - 4)]);
                else if (op.OperandType == System.Reflection.Emit.OperandType.InlineSwitch)
                    for (int i = 0, n = BitConverter.ToInt32(il, start + 1); i < n; i++)
                        successors[b].Add(blockOf[end + BitConverter.ToInt32(il, start + 5 + 4 * i)]);
                bool jumps = op == System.Reflection.Emit.OpCodes.Br || op == System.Reflection.Emit.OpCodes.Br_S
                    || op == System.Reflection.Emit.OpCodes.Leave || op == System.Reflection.Emit.OpCodes.Leave_S
                    || op == System.Reflection.Emit.OpCodes.Jmp || op == System.Reflection.Emit.OpCodes.Endfinally;
                if (!jumps && b + 1 < blocks) successors[b].Add(b + 1);
            }
            var reached = new bool[blocks];
            var stack = new Stack<int>();
            for (int skip = 0; skip < blocks; skip++)
            {
                // The block is on every path when no return can be reached without it.
                bool bypassed = false;
                if (skip != 0)
                {
                    Array.Clear(reached);
                    stack.Push(0);
                    reached[0] = true;
                    while (stack.Count > 0)
                    {
                        int b = stack.Pop();
                        if (exits[b]) { bypassed = true; stack.Clear(); break; }
                        foreach (var next in successors[b])
                            if (next != skip && !reached[next]) { reached[next] = true; stack.Push(next); }
                    }
                }
                if (bypassed) continue;
                int stop = skip + 1 < blocks ? blockStarts[skip + 1] : offsets.Count;
                for (int i = blockStarts[skip]; i < stop; i++) every.Add(offsets[i]);
            }
            return every;
        }

        /// <summary>Whether an instruction ends a basic block (a branch, switch, return or throw).</summary>
        static bool EndsBlock(System.Reflection.Emit.OpCode op) => op.FlowControl == System.Reflection.Emit.FlowControl.Branch
            || op.FlowControl == System.Reflection.Emit.FlowControl.Cond_Branch || op.FlowControl == System.Reflection.Emit.FlowControl.Return
            || op.FlowControl == System.Reflection.Emit.FlowControl.Throw || op == System.Reflection.Emit.OpCodes.Jmp;

        /// <summary>The offsets branches of a method body jump to.</summary>
        static HashSet<int> BranchTargets(byte[] il)
        {
            var targets = new HashSet<int>();
            for (int pos = 0; pos < il.Length;)
            {
                int start = pos;
                var op = NextInstruction(il, ref pos, out int operand);
                if (op.OperandType == System.Reflection.Emit.OperandType.ShortInlineBrTarget
                    || op.OperandType == System.Reflection.Emit.OperandType.InlineBrTarget)
                    targets.Add(pos + operand);
                else if (op.OperandType == System.Reflection.Emit.OperandType.InlineSwitch)
                    for (int i = 0; i < operand; i++) targets.Add(pos + BitConverter.ToInt32(il, start + 5 + 4 * i));
            }
            return targets;
        }

        /// <summary>Whether an instruction pushes a constant (a number, null or a literal string).</summary>
        static bool IsConstant(System.Reflection.Emit.OpCode op) => op == System.Reflection.Emit.OpCodes.Ldnull
            || op == System.Reflection.Emit.OpCodes.Ldstr || op == System.Reflection.Emit.OpCodes.Ldc_I4
            || op == System.Reflection.Emit.OpCodes.Ldc_I4_S || op == System.Reflection.Emit.OpCodes.Ldc_I8
            || op == System.Reflection.Emit.OpCodes.Ldc_R4 || op == System.Reflection.Emit.OpCodes.Ldc_R8
            || (op.Value >= System.Reflection.Emit.OpCodes.Ldc_I4_M1.Value && op.Value <= System.Reflection.Emit.OpCodes.Ldc_I4_8.Value);

        /// <summary>A field type whose object a reader may fill in place: a class that is no
        /// Unity object, string or delegate (a module, a list).</summary>
        static bool OwnedData(Type type) => !type.IsValueType && type != typeof(string)
            && !typeof(Object).IsAssignableFrom(type) && !typeof(Delegate).IsAssignableFrom(type);

        /// <summary>Snapshot of a scene's Edit-mode state: the SHA-256 digest of everything
        /// <see cref="SceneFiles.Save"/> writes, plus per-component SHA-256 digests keyed by
        /// <c>fileId</c> for components a save keeps as read (<see cref="SceneFiles.Writable"/>
        /// is false). Storing kept-component digests per <c>fileId</c> keeps partial deletions and
        /// hierarchy reorders order-independent across <see cref="SnapshotAfterSave"/>.</summary>
        internal sealed class EditModeSnapshot
        {
            internal readonly byte[] MainHash;
            internal readonly Dictionary<long, byte[]> KeptByFileId;
            internal readonly bool HasUnfiledKept;

            internal EditModeSnapshot(byte[] mainHash, Dictionary<long, byte[]> keptByFileId, bool hasUnfiledKept)
            {
                MainHash = mainHash;
                KeptByFileId = keptByFileId;
                HasUnfiledKept = hasUnfiledKept;
            }

            internal bool Matches(EditModeSnapshot other)
            {
                if (other == null || HasUnfiledKept || other.HasUnfiledKept) return false;
                if (!CryptographicOperations.FixedTimeEquals(MainHash, other.MainHash)) return false;
                if (KeptByFileId.Count != other.KeptByFileId.Count) return false;
                foreach (var pair in KeptByFileId)
                    if (!other.KeptByFileId.TryGetValue(pair.Key, out var cur)
                        || !CryptographicOperations.FixedTimeEquals(pair.Value, cur))
                        return false;
                return true;
            }
        }

        /// <summary>Computes a side-effect-free snapshot of a scene's serialized/authored
        /// Edit-mode hierarchy and state (excluding <see cref="SceneManagerInternal.KeptBySingleLoad"/>
        /// roots, shared engine worlds, runtime/render/physics caches and <c>[NonSerialized]</c> script
        /// fields, without invoking <c>OnBeforeSerialize</c>) so unmarked in-memory edits are detected
        /// before reloading from disk.</summary>
        internal static EditModeSnapshot CaptureEditModeSnapshot(SceneData scene)
        {
            using var mainHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            // The Feed* helpers write to the current one: each component a save keeps as read
            // gets its own per-fileId digest and isolated cycle table (see SnapshotAfterSave).
            IncrementalHash hash = mainHash;
            var keptByFileId = new Dictionary<long, byte[]>();
            bool hasUnfiledKept = false;
            var visited = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            var yamlBuffer = new StringBuilder(256);
            var yamlWriter = new UnityYamlWriter.Writer(yamlBuffer, s_EmptyIds, null, SnapshotObjectRef, null);
            void FeedByte(byte v) => hash.AppendData(new[] { v });
            void FeedBool(bool v) => FeedByte(v ? (byte)1 : (byte)0);
            void FeedString(string s)
            {
                if (s == null) { FeedByte(0); return; }
                FeedByte(1);
                var bytes = Encoding.UTF8.GetBytes(s);
                hash.AppendData(BitConverter.GetBytes(bytes.Length));
                hash.AppendData(bytes);
            }
            void FeedLong(long v) => hash.AppendData(BitConverter.GetBytes(v));
            void FeedInt(int v) => hash.AppendData(BitConverter.GetBytes(v));
            void FeedFloat(float v) => FeedInt(BitConverter.SingleToInt32Bits(v));
            void FeedObjectRef(Object uo)
            {
                if (uo is null) { FeedByte(0); return; }
                FeedByte(1);
                FeedBool(uo.m_Destroyed);
                FeedInt(uo.m_InstanceID);
            }
            void FeedVec2(Vector2 v) { FeedFloat(v.x); FeedFloat(v.y); }
            void FeedVec3(Vector3 v) { FeedFloat(v.x); FeedFloat(v.y); FeedFloat(v.z); }
            void FeedVec4(Vector4 v) { FeedFloat(v.x); FeedFloat(v.y); FeedFloat(v.z); FeedFloat(v.w); }
            void FeedColor(Color c) { FeedFloat(c.r); FeedFloat(c.g); FeedFloat(c.b); FeedFloat(c.a); }
            void FeedSerializedMembers(object target, Type targetType, bool guiStatePayload)
            {
                var members = SerializationRules.Members(targetType, guiStatePayload);
                FeedInt(members.Length);
                foreach (var m in members)
                {
                    FeedString(m.Name);
                    FeedSerializedValue(m.Field.GetValue(target), m.Shape, m.ElementShape);
                }
            }
            void FeedSerializedValue(object value, Shape shape, Shape elementShape)
            {
                if (value is null) { FeedByte(0); return; }
                switch (shape)
                {
                    case Shape.Bool: FeedByte(1); FeedBool((bool)value); return;
                    case Shape.SByte: FeedByte(2); FeedByte(unchecked((byte)(sbyte)value)); return;
                    case Shape.Byte: FeedByte(3); FeedByte((byte)value); return;
                    case Shape.Short: FeedByte(4); hash.AppendData(BitConverter.GetBytes((short)value)); return;
                    case Shape.UShort: FeedByte(5); hash.AppendData(BitConverter.GetBytes((ushort)value)); return;
                    case Shape.Int: FeedByte(6); FeedInt((int)value); return;
                    case Shape.UInt: FeedByte(7); hash.AppendData(BitConverter.GetBytes((uint)value)); return;
                    case Shape.Long: FeedByte(8); FeedLong((long)value); return;
                    case Shape.ULong: FeedByte(9); hash.AppendData(BitConverter.GetBytes((ulong)value)); return;
                    case Shape.Float: FeedByte(10); FeedFloat((float)value); return;
                    case Shape.Double: FeedByte(11); FeedLong(BitConverter.DoubleToInt64Bits((double)value)); return;
                    case Shape.Char: FeedByte(12); hash.AppendData(BitConverter.GetBytes((char)value)); return;
                    case Shape.String: FeedByte(13); FeedString((string)value); return;
                    case Shape.Enum:
                    {
                        var et = value.GetType();
                        FeedByte(14);
                        FeedString(et.FullName);
                        FeedLong(Enum.GetUnderlyingType(et) == typeof(ulong)
                            ? unchecked((long)Convert.ToUInt64(value))
                            : Convert.ToInt64(value));
                        return;
                    }
                    case Shape.UnityObject: FeedByte(15); FeedObjectRef(value as Object); return;
                    case Shape.LazyReference: FeedByte(16); FeedInt(LazyReferences.Id(value)); return;
                    case Shape.Vector2: FeedByte(17); FeedVec2((Vector2)value); return;
                    case Shape.Vector3: FeedByte(18); FeedVec3((Vector3)value); return;
                    case Shape.Vector4: FeedByte(19); FeedVec4((Vector4)value); return;
                    case Shape.Vector2Int:
                    {
                        var v = (Vector2Int)value;
                        FeedByte(20); FeedInt(v.x); FeedInt(v.y); return;
                    }
                    case Shape.Vector3Int:
                    {
                        var v = (Vector3Int)value;
                        FeedByte(21); FeedInt(v.x); FeedInt(v.y); FeedInt(v.z); return;
                    }
                    case Shape.Quaternion:
                    {
                        var q = (Quaternion)value;
                        FeedByte(22); FeedFloat(q.x); FeedFloat(q.y); FeedFloat(q.z); FeedFloat(q.w); return;
                    }
                    case Shape.Color: FeedByte(23); FeedColor((Color)value); return;
                    case Shape.Color32:
                    {
                        var c = (Color32)value;
                        FeedByte(24); FeedByte(c.r); FeedByte(c.g); FeedByte(c.b); FeedByte(c.a); return;
                    }
                    case Shape.Rect:
                    {
                        var r = (Rect)value;
                        FeedByte(25); FeedFloat(r.x); FeedFloat(r.y); FeedFloat(r.width); FeedFloat(r.height); return;
                    }
                    case Shape.RectInt:
                    {
                        var r = (RectInt)value;
                        FeedByte(26); FeedInt(r.x); FeedInt(r.y); FeedInt(r.width); FeedInt(r.height); return;
                    }
                    case Shape.Bounds:
                    {
                        var b = (Bounds)value;
                        FeedByte(27); FeedVec3(b.center); FeedVec3(b.extents); return;
                    }
                    case Shape.BoundsInt:
                    {
                        var b = (BoundsInt)value;
                        FeedByte(28);
                        FeedInt(b.xMin); FeedInt(b.yMin); FeedInt(b.zMin);
                        FeedInt(b.size.x); FeedInt(b.size.y); FeedInt(b.size.z);
                        return;
                    }
                    case Shape.Matrix4x4:
                    {
                        var m = (Matrix4x4)value;
                        FeedByte(29);
                        for (int i = 0; i < 16; i++) FeedFloat(m[i]);
                        return;
                    }
                    case Shape.LayerMask: FeedByte(30); FeedInt(((LayerMask)value).value); return;
                    case Shape.Hash128: FeedByte(31); FeedString(((Hash128)value).ToString()); return;
                    case Shape.RenderingLayerMask: FeedByte(32); hash.AppendData(BitConverter.GetBytes(((RenderingLayerMask)value).value)); return;
                    case Shape.SphericalHarmonicsL2:
                    {
                        var sh = (UnityEngine.Rendering.SphericalHarmonicsL2)value;
                        FeedByte(33);
                        for (int k = 0; k < UnityEngine.Rendering.SphericalHarmonicsL2.CoefficientCount; k++) FeedFloat(sh[k / 9, k % 9]);
                        return;
                    }
                    case Shape.PropertyName: FeedByte(34); FeedInt(((PropertyName)value).GetHashCode()); return;
                    case Shape.AnimationCurve:
                    {
                        var curve = (AnimationCurve)value;
                        FeedByte(35);
                        FeedInt((int)curve.preWrapMode);
                        FeedInt((int)curve.postWrapMode);
                        var keys = curve.keys;
                        FeedInt(keys.Length);
                        foreach (var k in keys)
                        {
                            FeedFloat(k.time); FeedFloat(k.value);
                            FeedFloat(k.inTangent); FeedFloat(k.outTangent);
                            FeedFloat(k.inWeight); FeedFloat(k.outWeight);
                            FeedInt((int)k.weightedMode);
                        }
                        return;
                    }
                    case Shape.Gradient:
                    {
                        var g = (Gradient)value;
                        FeedByte(36);
                        FeedInt((int)g.mode);
                        FeedInt((int)g.colorSpace);
                        var ckeys = g.colorKeys;
                        FeedInt(ckeys.Length);
                        foreach (var k in ckeys) { FeedColor(k.color); FeedFloat(k.time); }
                        var akeys = g.alphaKeys;
                        FeedInt(akeys.Length);
                        foreach (var k in akeys) { FeedFloat(k.alpha); FeedFloat(k.time); }
                        return;
                    }
                    case Shape.RectOffset:
                    {
                        var r = (RectOffset)value;
                        FeedByte(37);
                        FeedInt(r.left); FeedInt(r.right); FeedInt(r.top); FeedInt(r.bottom);
                        return;
                    }
                    case Shape.Array:
                    case Shape.List:
                    {
                        if (visited.TryGetValue(value, out int seenList)) { FeedByte(38); FeedInt(seenList); return; }
                        int listId = visited.Count;
                        visited[value] = listId;
                        FeedByte(39);
                        FeedInt(listId);
                        if (value is IList list)
                        {
                            FeedInt(list.Count);
                            for (int i = 0; i < list.Count; i++) FeedSerializedValue(list[i], elementShape, Shape.Unsupported);
                        }
                        return;
                    }
                    case Shape.Composite:
                    case Shape.GuiStyleState:
                    case Shape.ManagedReference:
                    {
                        var rt = value.GetType();
                        if (!rt.IsValueType)
                        {
                            if (visited.TryGetValue(value, out int seenObj)) { FeedByte(40); FeedInt(seenObj); return; }
                            int objId = visited.Count;
                            visited[value] = objId;
                            FeedByte(41);
                            FeedInt(objId);
                        }
                        else FeedByte(42);
                        FeedString(rt.FullName);
                        FeedSerializedMembers(value, rt, shape == Shape.GuiStyleState);
                        return;
                    }
                }
            }
            void FeedValue(object value)
            {
                if (value is null) { FeedByte(0); return; }
                if (value is Object uo) { FeedByte(1); FeedObjectRef(uo); return; }
                switch (value)
                {
                    case string s: FeedByte(2); FeedString(s); return;
                    case bool b: FeedByte(3); FeedBool(b); return;
                    case byte b8: FeedByte(4); FeedByte(b8); return;
                    case sbyte sb: FeedByte(5); FeedByte(unchecked((byte)sb)); return;
                    case short i16: FeedByte(6); hash.AppendData(BitConverter.GetBytes(i16)); return;
                    case ushort u16: FeedByte(7); hash.AppendData(BitConverter.GetBytes(u16)); return;
                    case int i32: FeedByte(8); FeedInt(i32); return;
                    case uint u32: FeedByte(9); hash.AppendData(BitConverter.GetBytes(u32)); return;
                    case long i64: FeedByte(10); FeedLong(i64); return;
                    case ulong u64: FeedByte(11); hash.AppendData(BitConverter.GetBytes(u64)); return;
                    case char ch: FeedByte(12); hash.AppendData(BitConverter.GetBytes(ch)); return;
                    case float f: FeedByte(13); FeedFloat(f); return;
                    case double d: FeedByte(14); FeedLong(BitConverter.DoubleToInt64Bits(d)); return;
                    case decimal m:
                        FeedByte(15);
                        foreach (int part in decimal.GetBits(m)) FeedInt(part);
                        return;
                    case IntPtr:
                    case UIntPtr:
                    case Delegate:
                    case Type:
                    case MemberInfo:
                    case Assembly:
                    case Module:
                    case SceneData:
                    case LoadedFile:
                        FeedByte(16);
                        return;
                }
                var type = value.GetType();
                if (IsEngineInternalType(type)) { FeedByte(17); return; }
                if (type.IsEnum)
                {
                    FeedByte(18);
                    FeedString(type.FullName);
                    if (Enum.GetUnderlyingType(type) == typeof(ulong))
                        FeedLong(unchecked((long)Convert.ToUInt64(value)));
                    else
                        FeedLong(Convert.ToInt64(value));
                    return;
                }
                if (!type.IsValueType)
                {
                    if (visited.TryGetValue(value, out int seenId))
                    {
                        FeedByte(21);
                        FeedInt(seenId);
                        return;
                    }
                    int id = visited.Count;
                    visited[value] = id;
                    FeedByte(22);
                    FeedInt(id);
                }
                if (value is Array arr)
                {
                    FeedByte(24);
                    FeedString(type.FullName);
                    FeedInt(arr.Rank);
                    for (int r = 0; r < arr.Rank; r++) FeedInt(arr.GetLength(r));
                    foreach (var item in arr) FeedValue(item);
                    return;
                }
                string ns = type.Namespace;
                if (ns != null && ns.StartsWith("System.Collections", StringComparison.Ordinal))
                {
                    if (value is IList list)
                    {
                        FeedByte(25);
                        FeedString(type.FullName);
                        FeedInt(list.Count);
                        for (int i = 0; i < list.Count; i++) FeedValue(list[i]);
                        return;
                    }
                    if (value is IDictionary dict)
                    {
                        FeedByte(26);
                        FeedString(type.FullName);
                        FeedInt(dict.Count);
                        foreach (DictionaryEntry entry in dict)
                        {
                            FeedValue(entry.Key);
                            FeedValue(entry.Value);
                        }
                        return;
                    }
                }
                FeedByte(27);
                FeedString(type.FullName);
                foreach (var f in SnapshotFields(type)) FeedValue(f.GetValue(value));
            }
            void FeedGameObject(GameObject go)
            {
                FeedString(go.m_Name);
                FeedString(go.m_Tag);
                FeedInt(go.m_Layer);
                FeedBool(go.m_IsActive);
                hash.AppendData(BitConverter.GetBytes(go.m_StaticEditorFlags));
                hash.AppendData(BitConverter.GetBytes(go.m_NavMeshLayer));
                FeedObjectRef(go.m_Icon);
                FeedInt((int)go.hideFlags);
                FeedBool(go.m_PendingDestroy);
            }
            void FeedComponent(Component c, long fileId, bool hasFileId)
            {
                var type = c.GetType();
                FeedString(type.FullName);
                FeedString(c.m_Name);
                FeedInt((int)c.hideFlags);
                FeedBool(c.m_PendingDestroy);
                // A save writes m_Enabled for every Behaviour, Renderer and Collider (SceneFiles.Enabled).
                if (SceneFiles.Enabled(c) is bool enabled) FeedBool(enabled);
                if (c is MonoBehaviour mb)
                {
                    FeedByte(1);
                    FeedSerializedMembers(mb, type, false);
                    return;
                }
                if (SceneFiles.Writable(type))
                {
                    FeedByte(2);
                    yamlBuffer.Clear();
                    c.WriteSerialized(yamlWriter);
                    FeedString(yamlBuffer.ToString());
                    return;
                }
                // Components marked EnabledOnlySerializedState have no serialized fields beyond m_Enabled,
                // so any saved instance is written completely by SceneFiles.WriteComponent.
                if (type.IsDefined(typeof(EnabledOnlySerializedStateAttribute), inherit: false))
                {
                    FeedByte(4);
                    return;
                }
                FeedByte(3);
                using var compHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var prevHash = hash;
                var prevVisited = visited;
                hash = compHash;
                visited = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
                FeedLong(fileId);
                FeedString(type.FullName);
                if (c is Renderer r)
                {
                    yamlBuffer.Clear();
                    r.WriteRendererData(yamlWriter, includeEnabled: false);
                    FeedString(yamlBuffer.ToString());
                }
                else if (c is Collider col)
                {
                    yamlBuffer.Clear();
                    col.WriteColliderData(yamlWriter, includeEnabled: false);
                    FeedString(yamlBuffer.ToString());
                }
                foreach (var f in ReadStateFields(type))
                {
                    if (c is UnityEngine.VFX.VisualEffect vfx && f.Name == "m_Serialized")
                    {
                        FeedValue(vfx.SnapshotSheet());
                        continue;
                    }
                    if (c is CompositeCollider2D composite
                        && composite.generationType != CompositeCollider2D.GenerationType.Manual
                        && (f.Name == "m_Paths" || f.Name == "m_HavePaths"))
                        continue;
                    FeedValue(f.GetValue(c));
                }
                hash = prevHash;
                visited = prevVisited;
                if (hasFileId && !keptByFileId.ContainsKey(fileId))
                    keptByFileId[fileId] = compHash.GetHashAndReset();
                else
                    hasUnfiledKept = true;
            }
            void Visit(Transform t)
            {
                var go = t.m_GameObject;
                if (go == null || go.m_Destroyed) return;
                bool hasGoId = scene.FileIds.TryGetValue(go, out long goId);
                FeedBool(hasGoId);
                FeedLong(hasGoId ? goId : 0L);
                FeedGameObject(go);
                FeedInt(go.m_Components.Count);
                foreach (var c in go.m_Components)
                {
                    if (c == null || c.m_Destroyed) { FeedInt(0); continue; }
                    FeedInt(1);
                    bool hasCid = scene.FileIds.TryGetValue(c, out long cid);
                    FeedBool(hasCid);
                    FeedLong(hasCid ? cid : 0L);
                    FeedComponent(c, cid, hasCid);
                }
                FeedInt(t.m_Children.Count);
                foreach (var child in t.m_Children) Visit(child);
            }
            int rootCount = 0;
            foreach (var root in scene.Roots)
            {
                if (root == null || root.m_Destroyed || SceneManagerInternal.KeptBySingleLoad(root)) continue;
                rootCount++;
                Visit(root.m_Transform);
            }
            FeedInt(rootCount);
            FeedObjectRef(scene.LightingSettings);
            return new EditModeSnapshot(mainHash.GetHashAndReset(), keptByFileId, hasUnfiledKept);
        }

        /// <summary>The Edit-mode snapshot after a save wrote the scene: what the save writes as it
        /// is now, and each surviving component a save keeps as read (<see cref="SceneFiles.Writable"/>
        /// is false) as the file still holds it from <paramref name="before"/> (keyed by <c>fileId</c>,
        /// so deleting or reordering other kept components still reloads cleanly). Once the save leaves
        /// no such components in the scene, the current snapshot is exact. An edit to a surviving such
        /// component is not in the file, so the reload that would lose it does not happen. Null (no
        /// clean reload) when an unfiled or newly added such component has no prior digest.</summary>
        internal static EditModeSnapshot SnapshotAfterSave(SceneData scene, EditModeSnapshot before)
        {
            var now = CaptureEditModeSnapshot(scene);
            if (now.HasUnfiledKept) return null;
            if (now.KeptByFileId.Count == 0) return now;
            if (before == null) return null;
            var kept = new Dictionary<long, byte[]>(now.KeptByFileId.Count);
            foreach (var fileId in now.KeptByFileId.Keys)
            {
                if (!before.KeptByFileId.TryGetValue(fileId, out var prior)) return null;
                kept[fileId] = prior;
            }
            return new EditModeSnapshot(now.MainHash, kept, false);
        }

        /// <summary>Whether an open Edit-mode scene matches its file on disk with no unsaved
        /// in-memory additions, deletions, dirty flag or unmarked state edits, so entering Play
        /// mode with scene reload enabled can destroy its Edit-mode objects and reload it fresh via
        /// <see cref="SceneLoader.BuildPrepared"/>.</summary>
        static bool CanReloadFromFile(SceneData scene)
        {
            if (scene == null || !scene.IsLoaded || scene.IsDirty) return false;
            if (string.IsNullOrEmpty(scene.LoadKey ?? scene.Path)) return false;
            if (scene.EditModeSnapshot == null) return false;
            if (RenderSettings.IsModified(scene)) return false;
            foreach (var pair in scene.FileIds)
            {
                var obj = pair.Key;
                if (obj is null) return false;
                if (obj.m_Destroyed && !MissingScripts.IsMissing(obj)) return false;
            }
            foreach (var root in scene.Roots)
            {
                if (root == null || root.m_Destroyed || SceneManagerInternal.KeptBySingleLoad(root)) continue;
                if (!AllFromFile(root.m_Transform, scene.FileIds)) return false;
            }
            return ((EditModeSnapshot)scene.EditModeSnapshot).Matches(CaptureEditModeSnapshot(scene));
        }

        static bool AllFromFile(Transform t, Dictionary<Object, long> fileIds)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return true;
            if (!fileIds.ContainsKey(go)) return false;
            foreach (var c in go.m_Components)
            {
                if (c == null || c.m_Destroyed) continue;
                if (!fileIds.ContainsKey(c)) return false;
            }
            foreach (var child in t.m_Children)
                if (!AllFromFile(child, fileIds)) return false;
            return true;
        }

        /// <summary>All-or-nothing Edit-mode teardown of open scenes before Play mode begins: if
        /// every loaded non-DDOL open scene matches its file on disk and can be re-read, destroys
        /// their Edit-mode objects (sending Edit-mode OnDisable/OnDestroy, matching
        /// tests/projects/scenereloadoff domain), tears down per-scene GI/NavMesh state, keeps
        /// DontSave roots in <see cref="SceneRegistry.Detached"/> and returns the pre-read
        /// documents to build fresh in Play mode. If any open scene cannot reload cleanly, leaves
        /// all open scenes untouched so baked lighting is never partially duplicated.</summary>
        static List<(SceneData Scene, List<YDocument> Documents)> PrepareOpenSceneReloads()
        {
            var eligible = new List<SceneData>();
            foreach (var scene in SceneRegistry.Loaded.ToArray())
            {
                if (SceneRegistry.IsDontDestroyOnLoad(scene) || !scene.IsLoaded) continue;
                if (!CanReloadFromFile(scene)) return null;
                eligible.Add(scene);
            }
            if (eligible.Count == 0) return null;
            var candidates = new List<(SceneData Scene, List<YDocument> Documents)>(eligible.Count);
            foreach (var scene in eligible)
            {
                var documents = SceneLoader.ReadDocumentsForReload(scene);
                if (documents == null) return null;
                // An active scene without RenderSettings of its own whose file has them now (a save
                // writes the default document) would put them in effect on reload: skip reload when
                // those in effect changed or differ from the document that would be loaded.
                var rsDoc = documents.Find(d => d.ClassId == RenderSettingsClassId);
                if (rsDoc != null && RenderSettings.WouldChangeInEffect(scene, rsDoc.Body)) return null;
                candidates.Add((scene, documents));
            }
            foreach (var (scene, _) in candidates)
            {
                SceneNavMesh.SceneUnloaded(scene.Handle.Value);
                RealtimeGI.SceneUnloaded(scene.Handle.Value);
                foreach (var root in scene.Roots.ToArray())
                {
                    if (root == null) continue;
                    if (SceneManagerInternal.KeptBySingleLoad(root))
                        SceneRegistry.MoveToScene(root, SceneRegistry.Detached);
                    else
                        Object.DestroyImmediate(root);
                }
                scene.FileIds.Clear();
                scene.StrippedIds.Clear();
                scene.MissingPrefabErrors = null;
                scene.EditModeSnapshot = null;
            }
            LightmapSettings.Reset();
            return candidates;
        }

        /// <summary>The open scenes play, after the BeforeSceneLoad initializers: cleanly reloaded
        /// file-backed scenes wake as Play-mode loads (<see cref="SceneLoader.ActivateRoots"/>, fresh
        /// runtime ids for prefab instances and positive fileID-ordered ids for scene objects); kept
        /// scenes (<c>reloaded: false</c>) and dirty/untitled/edited open scenes wake their existing
        /// objects in hierarchy order (unmeasured). All scenes are processed (IProcessSceneWithReport,
        /// [PostProcessScene]). <paramref name="reloaded"/>: missing prefabs are reported again and
        /// sceneLoaded follows; kept scenes raise no sceneLoaded and no activeSceneChanged (matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/scenereloadoff; whether a kept scene reports
        /// its missing prefabs again is not measured: it does not). Their objects are no prefab
        /// instances in Play mode (measured for reloaded scenes only).</summary>
        internal static void PlayOpenScenes(bool reloaded, Dictionary<SceneData, IReadOnlyList<GameObject>> reloadedRoots = null)
        {
            s_EditModeStartRoots = null;
            s_ForceKeepStartSceneForPlay = false;
            var scenes = SceneRegistry.Loaded.ToArray();
            try
            {
                var keptComponents = new List<Component>();
                foreach (var scene in scenes)
                {
                    if (reloadedRoots != null && reloadedRoots.ContainsKey(scene)) continue;
                    DisabledModules.PruneScene(scene);
                    foreach (var root in scene.Roots.ToArray())
                        if (root != null)
                        {
                            Unlink(root.m_Transform);
                            Collect(root.m_Transform, keptComponents);
                        }
                }
                if (keptComponents.Count != 0) Lifecycle.Activate(keptComponents);
                if (reloadedRoots != null)
                    foreach (var scene in scenes)
                        if (reloadedRoots.TryGetValue(scene, out var roots))
                            SceneLoader.ActivateRoots(roots);
                if (reloaded)
                    foreach (var scene in scenes) SceneLoader.LogMissingPrefabs(scene);
                foreach (var scene in scenes)
                    EditorInitialization.ProcessScene(new Scene(scene.Handle));
            }
            finally
            {
                if (reloadedRoots != null)
                    foreach (var scene in reloadedRoots.Keys)
                        if (SceneRegistry.Loaded.Contains(scene) && scene.LoadingState == Scene.LoadingState.Loading)
                            scene.LoadingState = Scene.LoadingState.Loaded;
            }
            if (!reloaded) return;
            for (int i = 0; i < scenes.Length; i++)
                SceneManager.Internal_SceneLoaded(new Scene(scenes[i].Handle),
                    i == 0 ? SceneManagerInternal.PlayModeEntry : LoadSceneMode.Additive);
        }

        static void Unlink(Transform t)
        {
            PrefabLinks.Unlink(t.m_GameObject);
            foreach (var c in t.m_GameObject.m_Components) PrefabLinks.Unlink(c);
            foreach (var child in t.m_Children) Unlink(child);
        }

        static void Collect(Transform t, List<Component> into)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;
            foreach (var c in go.m_Components)
                if (!c.m_Destroyed) into.Add(c);
            foreach (var child in t.m_Children) Collect(child, into);
        }

        /// <summary>Destroys playing scene roots (including objects spawned reentrantly inside
        /// OnDisable/OnDestroy and detached objects created during Play mode). Pre-Play internal
        /// detached holders such as the Editor Scene Camera stay alive until shutdown.</summary>
        internal static void DestroyPlayModeObjects(bool destroyDetached = false)
        {
            for (int pass = 0; pass < 8; pass++)
            {
                bool destroyedAny = false;
                var scenes = new List<SceneData>(SceneRegistry.Loaded);
                scenes.Add(SceneRegistry.DontDestroyOnLoad);
                foreach (var scene in scenes)
                {
                    if (scene == null || scene.Roots.Count == 0) continue;
                    foreach (var root in scene.Roots.ToArray())
                    {
                        if (root != null && !root.m_Destroyed)
                        {
                            Object.DestroyImmediate(root);
                            destroyedAny = true;
                        }
                    }
                }
                if (destroyDetached)
                {
                    foreach (var root in SceneRegistry.Detached.Roots.ToArray())
                    {
                        if (root != null && !root.m_Destroyed)
                        {
                            Object.DestroyImmediate(root);
                            destroyedAny = true;
                        }
                    }
                }
                else if (InteractiveEditMode)
                {
                    var editCam = EditModeView.CameraObject;
                    foreach (var root in SceneRegistry.Detached.Roots.ToArray())
                    {
                        if (root == null || root.m_Destroyed) continue;
                        if (ReferenceEquals(root, editCam) || s_PrePlayDetachedRoots.Contains(root))
                            continue;
                        Object.DestroyImmediate(root);
                        destroyedAny = true;
                    }
                }
                if (!destroyedAny) break;
            }
        }

        static void PruneDestroyedRenderRegistrations()
        {
            for (int i = Light.s_Enabled.Count - 1; i >= 0; i--)
            {
                var l = Light.s_Enabled[i];
                if (l == null || l.m_Destroyed || l.m_GameObject == null || l.m_GameObject.m_Destroyed)
                    Light.s_Enabled.RemoveAt(i);
            }
            for (int i = Camera.s_Enabled.Count - 1; i >= 0; i--)
            {
                var c = Camera.s_Enabled[i];
                if (c == null || c.m_Destroyed || c.m_GameObject == null || c.m_GameObject.m_Destroyed)
                    Camera.s_Enabled.RemoveAt(i);
            }
        }

        static void EnterInteractivePlayMode()
        {
            long tAll = PlayPerfNow();
            EditModeView.CancelInteraction();
            s_DirectPlayPreparedReload = null;
            s_DirectPlayPreparedFirstScene = null;
            var options = PlayModeOptionsOverride ?? (EditorSettings.enterPlayModeOptionsEnabled
                ? EditorSettings.enterPlayModeOptions
                : EnterPlayModeOptions.None);
            PlayModeOptionsOverride = null;

            bool reloadDomain = (options & EnterPlayModeOptions.DisableDomainReload) == 0
                && GameDomain.CanReloadCollectible;
            bool reloadScene = (options & EnterPlayModeOptions.DisableSceneReload) == 0 || reloadDomain;

            // Snapshot pre-Play detached roots (e.g. Editor Scene Camera) so Play-mode detached
            // objects (particle lights, HideFlags.DontSave helpers) are cleaned up on ExitPlayMode.
            s_PrePlayDetachedRoots.Clear();
            foreach (var root in SceneRegistry.Detached.Roots)
                if (root != null && !root.m_Destroyed) s_PrePlayDetachedRoots.Add(root);

            // Snapshot every currently open scene (including unsaved edits and isDirty flags) into
            // a private directory inside UnboundDirectory before Play mode touches anything.
            long tSnap = PlayPerfNow();
            s_InteractivePlaySnapshot = CaptureOpenScenesSnapshot("PlaySnapshots");
            double msSnap = PlayPerfMs(tSnap);

            Application.Internal_PlayModeStarting();
            BeginEnteringPlayMode();
            Dictionary<SceneData, IReadOnlyList<GameObject>> reloadedRoots = null;
            double msAtlas = 0, msLeaveEdit = 0, msDestroyPre = 0, msReloadDomain = 0, msLoadEditorDom = 0, msKeepDomain = 0;
            try
            {
                long t0 = PlayPerfNow();
                UnityEngine.U2D.SpriteAtlasPacking.PackV1ForPlayMode();
                msAtlas = PlayPerfMs(t0);
                t0 = PlayPerfNow();
                LeaveEditModeForPlay();
                msLeaveEdit = PlayPerfMs(t0);
                if (reloadDomain)
                {
                    t0 = PlayPerfNow();
                    OnClosePrefabEditSessions?.Invoke(false);
                    AssemblyReloadEvents.RaiseBefore();
                    foreach (var scene in SceneRegistry.Loaded.ToArray())
                    {
                        if (scene == null || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                        SceneNavMesh.SceneUnloaded(scene.Handle.Value);
                        RealtimeGI.SceneUnloaded(scene.Handle.Value);
                        DestroyRootsForReload(scene.Roots);
                    }
                    DestroyRootsForReload(SceneRegistry.DontDestroyOnLoad.Roots);
                    SceneRegistry.ClearPlayModeScenes();
                    msDestroyPre = PlayPerfMs(t0);
                    t0 = PlayPerfNow();
                    EditStartupDomainReload.ReloadInProcess(collectible: true);
                    msReloadDomain = PlayPerfMs(t0);
                    t0 = PlayPerfNow();
                    EditorInitialization.LoadEditorDomain(enteringPlayMode: true, alreadyLeftEditMode: true);
                    msLoadEditorDom = PlayPerfMs(t0);
                }
                else
                {
                    t0 = PlayPerfNow();
                    EditorInitialization.EnterPlayModeMethodsKeepingTheDomain();
                    if (!reloadScene)
                        StopOpenScenesForPlay();
                    msKeepDomain = PlayPerfMs(t0);
                }
            }
            finally { EndEnteringPlayMode(); }

            long tRestore = PlayPerfNow();
            if (reloadScene)
                reloadedRoots = RestoreOpenScenesSnapshot(s_InteractivePlaySnapshot, playModeEntry: true, deleteTempFiles: false);
            double msRestore = PlayPerfMs(tRestore);

            FixPlayModeBuildList();
            Time.ResetForPlayMode();
            double msRuntimeInitPre = 0, msPlayScenes = 0, msSendStart = 0, msRuntimeInitAfter = 0;
            try
            {
                long tRi = PlayPerfNow();
                RuntimeInitializers.Run(RuntimeInitializeLoadType.SubsystemRegistration);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterAssembliesLoaded);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSplashScreen);
                try { RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad); }
                finally
                {
                    if (reloadedRoots != null)
                        foreach (var roots in reloadedRoots.Values)
                            foreach (var root in roots) root.m_AwaitingSceneAwake = false;
                }
                msRuntimeInitPre = PlayPerfMs(tRi);
                long tPlay = PlayPerfNow();
                PlayOpenScenes(reloaded: reloadScene, reloadedRoots);
                msPlayScenes = PlayPerfMs(tPlay);
            }
            finally
            {
                if (reloadedRoots != null)
                {
                    foreach (var roots in reloadedRoots.Values)
                        foreach (var root in roots) root.m_AwaitingSceneAwake = false;
                    foreach (var scene in reloadedRoots.Keys)
                        if (SceneRegistry.Loaded.Contains(scene) && scene.LoadingState == Scene.LoadingState.Loading)
                            scene.LoadingState = Scene.LoadingState.Loaded;
                }
            }
            long tStart = PlayPerfNow();
            PlayerLoopDriver.SendPlayModeStart();
            msSendStart = PlayPerfMs(tStart);
            long tAfter = PlayPerfNow();
            RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterSceneLoad);
            msRuntimeInitAfter = PlayPerfMs(tAfter);
            ActiveEditorTracker.MarkAllDirtyForPlayMode();
            PlayerLoopDriver.RestartPlayMode(s_SingleSceneOpenedThisEditorUpdate);
            BumpSessionGeneration();
            PlayPerfLog($"EnterPlay(reloadDom={reloadDomain},reloadScene={reloadScene}) total={PlayPerfMs(tAll):F1}ms snap={msSnap:F1}ms atlas={msAtlas:F1}ms leaveEdit={msLeaveEdit:F1}ms destroyPre={msDestroyPre:F1}ms reloadDom={msReloadDomain:F1}ms loadEdDom={msLoadEditorDom:F1}ms keepDom={msKeepDomain:F1}ms restore={msRestore:F1}ms rtInitPre={msRuntimeInitPre:F1}ms playScenes={msPlayScenes:F1}ms sendStart={msSendStart:F1}ms rtInitAfter={msRuntimeInitAfter:F1}ms");
        }

        static void ExitPlayMode()
        {
            if (InteractiveEditMode)
            {
                long tAll = PlayPerfNow();
                EditModeView.CancelInteraction();
                BeginLeavingPlayMode();
                long tQuit = PlayPerfNow();
                EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.ExitingPlayMode);
                Lifecycle.Broadcast(m => m.OnApplicationQuit, null);
                if (Compat.QuitCallbacksMeasured) Application.Internal_PlayModeQuitting();
                double msQuit = PlayPerfMs(tQuit);
                long tDestroy = PlayPerfNow();
                DestroyPlayModeObjects();
                AssetBundle.UnloadAllAssetBundles(unloadAllObjects: true);
                s_PrePlayDetachedRoots.Clear();
                StaticBatchingUtility.ResetDomainState();
                FrameBuilder.ClearDomainState();
                PruneDestroyedRenderRegistrations();
                RenderTexture.ReleaseTemporariesForDomainReload();
                GpuHandleLease.DrainPendingReleases(flushStream: false);
                if (Native.IsReady) GfxStream.Flush();
                double msDestroy = PlayPerfMs(tDestroy);
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                Time.timeScale = 1f;
                AudioListener.pause = false;
                EndLeavingPlayMode();
                var snapshot = s_InteractivePlaySnapshot;
                s_InteractivePlaySnapshot = null;
                long tRestore = PlayPerfNow();
                RestoreOpenScenesSnapshot(snapshot, playModeEntry: false, deleteTempFiles: true);
                double msRestore = PlayPerfMs(tRestore);
                PruneDestroyedRenderRegistrations();
                if (Selection.activeObject != null && Selection.activeObject.m_Destroyed)
                    Selection.activeObject = null;
                EditorApplication.ClearPlayModePause();
                BumpSessionGeneration();
                EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.EnteredEditMode);
                PlayPerfLog($"ExitPlay total={PlayPerfMs(tAll):F1}ms quit={msQuit:F1}ms destroy={msDestroy:F1}ms restore={msRestore:F1}ms");
                return;
            }
            var setup = s_VirtualPlayerEditScenes;
            EditorSceneManager.PreparedSceneSetup[] preparedRestore = null;
            if (VirtualPlayerActivation.SynchronizesPlayMode && setup != null)
            {
                string stopProblem = s_VirtualPlayerRestoreProblem;
                if (stopProblem == null && setup.Length > 0)
                    EditorSceneManager.TryPrepareSceneSetup(setup, out preparedRestore, out stopProblem);
                if (stopProblem != null)
                {
                    Debug.LogWarning(stopProblem);
                    return;
                }
            }
            BeginLeavingPlayMode();
            EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.ExitingPlayMode);
            Lifecycle.Broadcast(m => m.OnApplicationQuit, null);
            if (Compat.QuitCallbacksMeasured) Application.Internal_PlayModeQuitting();
            DestroyPlayModeObjects();
            EndLeavingPlayMode();
            s_VirtualPlayerEditScenes = null;
            s_VirtualPlayerRestoreProblem = null;
            if (preparedRestore is { Length: > 0 })
            {
                SceneRegistry.ClearPlayModeScenes();
                EditorSceneManager.OpenPreparedSceneSetup(preparedRestore);
            }
            else SceneRegistry.ResetToUntitled();
            // The unpause subscriber observes the Edit scene (tests/projects/mppmclones).
            if (Compat.EditorPauseEventsMeasured) EditorApplication.ClearPlayModePause();
            EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.EnteredEditMode);
        }

        static bool s_EditModeUpdateRequested;

        internal static void QueuePlayerLoopUpdate() => s_EditModeUpdateRequested = true;

        internal static void RunQueuedEditModeUpdate()
        {
            if (!s_EditModeUpdateRequested) return;
            s_EditModeUpdateRequested = false;
            Lifecycle.RunPendingStarts();
            Lifecycle.RunUpdate();
            Lifecycle.RunLateUpdate();
        }

        static readonly Dictionary<Type, bool> s_RunsInEditMode = new Dictionary<Type, bool>();

        internal static void ClearDomainCaches()
        {
            lock (s_RunsInEditMode) s_RunsInEditMode.Clear();
            lock (s_SnapshotFields) s_SnapshotFields.Clear();
            lock (s_ReadStateFields) s_ReadStateFields.Clear();
            OnClearCustomEditorCache?.Invoke();
        }

        /// <summary>Whether a script's messages run now: always in Play mode; in Edit mode only
        /// for [ExecuteAlways] and [ExecuteInEditMode] scripts.</summary>
        internal static bool Runs(MonoBehaviour behaviour)
        {
            if (IsPlaying) return true;
            var type = behaviour.GetType();
            lock (s_RunsInEditMode)
            {
                if (!s_RunsInEditMode.TryGetValue(type, out var runs))
                {
                    runs = type.IsDefined(typeof(ExecuteAlways), true) || type.IsDefined(typeof(ExecuteInEditMode), true);
                    s_RunsInEditMode[type] = runs;
                }
                return runs;
            }
        }
    }
}
