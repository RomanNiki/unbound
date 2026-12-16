using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Unbound.Runtime;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEditor.Scripting.ScriptCompilation;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// Reloads Direct Play's collectible Edit-startup <see cref="GameDomain"/> into a fresh
    /// non-collectible Play domain after <c>OnPostprocessAllAssets</c> runs at project open
    /// (Unity 6000.0, <c>tests/projects/startupeditorupdates</c>): every Edit-domain static field
    /// and delegate is cleared while imported pure-engine assets (<see cref="Texture2D"/>,
    /// <see cref="Sprite"/>, etc.), <see cref="SessionState"/>, <see cref="PlayerPrefs"/> and
    /// <see cref="SettingsAssets"/> stay intact in memory, and unsaved dirty YAML/created assets
    /// that hold scripted types from the Edit domain are round-tripped in memory into the new
    /// domain with their dirty state preserved.
    /// </summary>
    internal static class EditStartupDomainReload
    {
        internal sealed class CapturedAsset
        {
            internal string Guid;
            internal string Path;
            internal string Yaml;
            internal long MainFileId;
            internal bool Created;
            internal bool Unsaved;
            internal bool MainRemoved;
            internal List<long> AddedFileIds;
            internal List<(long FileId, int Count)> Dirty = new List<(long, int)>();
        }

        /// <summary>Engine and Editor types whose static delegate/event fields game code can
        /// subscribe to during Edit-mode startup import. Explicit so sweeping never invokes static
        /// constructors on unrelated engine classes.</summary>
        static readonly Type[] s_DelegateOwners =
        {
            typeof(EditorApplication),
            typeof(AssemblyReloadEvents),
            typeof(Selection),
            typeof(Undo),
            typeof(Application),
            typeof(SceneManager),
            typeof(EditorSceneManager),
            typeof(CompilationPipeline),
            typeof(UnityEditor.Build.BuildDefines),
            typeof(RenderPipelineManager),
            typeof(GraphicsSettings),
            typeof(QualitySettings),
            typeof(PrefabUtility),
            typeof(PrefabStageUtility),
            typeof(PrefabStage),
            typeof(SceneHierarchyHooks),
            typeof(Lightmapping),
            typeof(SceneView),
            typeof(EditorWindow),
            typeof(PlayModeTintResolver),
            typeof(EditorBuildSettings),
            typeof(EditorUserBuildSettings),
            typeof(EditorUtility),
            typeof(EditorPrefs),
            typeof(ObjectFactory),
            typeof(ObjectChangeEvents),
            typeof(SettingsService),
            typeof(SceneVisibilityManager),
            typeof(AssetDatabase),
            typeof(Menu),
            typeof(Editor),
            typeof(MaterialEditor),
            typeof(Tools),
            typeof(EditorSnapSettings),
            typeof(GridSettings),
            typeof(GridSnapping),
            typeof(UnityEditor.EditorTools.ToolManager),
            typeof(UnityEditor.EditorTools.EditorTools),
            typeof(UnityEditor.EditorTools.EditorToolManager),
            typeof(ActiveEditorTracker),
            typeof(UnityEditor.Analytics.AnalyticsSettings),
            typeof(ClipboardUtility),
            typeof(SpriteUtilityWindow),
            typeof(UnityEditor.AI.NavMeshEditorHelpers),
            typeof(Unity.Profiling.Memory.MemoryProfiler),
            typeof(AnimationMode),
            typeof(AnimationUtility),
            typeof(Canvas),
            typeof(Font),
            typeof(UnityEngine.U2D.SpriteAtlasManager),
            typeof(UnityEngine.Tilemaps.Tilemap),
            typeof(RectTransform),
            typeof(UnityEngineInternal.Input.NativeInputSystem),
            typeof(SendMouseEvents),
            typeof(AudioSettings),
            typeof(SubsystemManager),
            typeof(UnityEngine.Analytics.AnalyticsSessionInfo),
            typeof(BuildPlayerWindow),
            typeof(UnityEditor.VFX.VisualEffectResource),
            typeof(TagManager),
            typeof(UnityEditor.PackageManager.Events),
            typeof(UnityEditor.ShortcutManagement.ShortcutManager),
            typeof(UnityEditor.MPE.ChannelService),
            typeof(UnityEngine.TextCore.Text.FontAsset),
            typeof(Camera),
            typeof(LightProbes),
            typeof(SortingLayer),
            typeof(EditorGUI),
            typeof(UnityEngine.UIElements.UIElementsRuntimeUtility),
            typeof(UnityEngine.UIElements.UIElementsUtility),
            typeof(CustomRenderTextureManager),
            typeof(UnityEngine.Video.VideoPlayer),
            typeof(Physics),
            typeof(UnityEngine.XR.XRDevice),
            typeof(CanvasRenderer),
            typeof(UnityEngine.TextCore.Text.TextGenerator),
            typeof(UnityEngine.TextCore.Text.TextGenerationSettings),
            typeof(UnityEditor.UIElements.Bindings.SerializedObjectBindingContext),
            typeof(UnityEditor.ShortcutManagement.ContextManager),
            typeof(AudioSettings.Mobile),
            typeof(RemoteSettings),
            typeof(EditorGUIUtility),
            typeof(UnityEditor.VersionControl.Provider),
            typeof(UnityEngine.Android.AndroidApplication),
            typeof(UnityEngine.UnityConsent.EndUserConsent),
            typeof(UnityEditor.Toolbars.PlayModeButtons),
            typeof(IMGUITextHandle),
            typeof(AssemblyLoadContext),
            typeof(AppContext),
            typeof(System.ComponentModel.TypeDescriptor),
        };

        /// <summary>Performs the Edit-startup-to-Play domain reload in process. Returns true when
        /// the old collectible load context was verified collected (or there was none to collect).</summary>
        internal static bool Reload() => ReloadInProcess(collectible: false, updatedAssemblies: null);

        /// <summary>Performs an in-process domain reload of the collectible <see cref="GameDomain"/>,
        /// optionally replacing the assembly list with freshly compiled outputs. Keeping
        /// <paramref name="collectible"/> true allows repeated reloads across Edit/Play transitions
        /// and script recompilations in interactive Edit mode without restarting the process.</summary>
        internal static bool ReloadInProcess(bool collectible, List<GameAssembly> updatedAssemblies = null)
        {
            if (!GameDomain.CanReloadCollectible) return true;
            long tAll = EditorSession.PlayPerfNow();
            long t0 = EditorSession.PlayPerfNow();
            var captured = CaptureAndEvict(out var weak, out int oldGeneration, out bool pinnedByNativeCallbacks);
            double msCapture = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            int gcPasses = 0;
            bool collected = !pinnedByNativeCallbacks && WaitForUnload(weak, out gcPasses);
            double msUnload = EditorSession.PlayPerfMs(t0);
            Unbound.MonoGCHandle.FinishDomainUnload(oldGeneration, freeHandles: collected);
            Unbound.Runtime.Jobs.TransformAccessArrayData.FinishDomainUnload(oldGeneration, freeHandles: collected);
            GpuHandleLease.DrainPendingReleases(flushStream: true);
            if (!collected && !pinnedByNativeCallbacks)
                Debug.LogWarning("Unbound: the previous collectible game domain stayed referenced after reload; continuing with a fresh domain.");
            t0 = EditorSession.PlayPerfNow();
            GameDomain.ReloadAfterUnload(collectible: collectible, updatedAssemblies: updatedAssemblies);
            MainThreadContext.Instance.InstallCurrentDomainContext(force: false);
            double msReload = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            RestoreCapturedAssets(captured);
            double msRestore = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            try { RenderPipelineManager.ActivateConfiguredPipelineTag(); }
            catch (Exception e) { Debug.LogException(e); }
            double msPipe = EditorSession.PlayPerfMs(t0);
            EditorSession.PlayPerfLog($"ReloadInProcess total={EditorSession.PlayPerfMs(tAll):F1}ms captureEvict={msCapture:F1}ms waitUnload={msUnload:F1}ms(collected={collected},passes={gcPasses},nativePinned={pinnedByNativeCallbacks}) domainLoad={msReload:F1}ms restoreAssets={msRestore:F1}ms(n={captured.Count}) pipeTag={msPipe:F1}ms");
            return collected;
        }

        /// <summary>Runs in a non-inlined frame so no local variable holding <c>oldContext</c> or
        /// old-domain objects survives on the caller's stack when <see cref="WaitForUnload"/> runs GC.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static List<CapturedAsset> CaptureAndEvict(out WeakReference weak, out int oldGeneration, out bool pinnedByNativeCallbacks)
        {
            var oldContext = GameDomain.CurrentContext;
            oldGeneration = GameDomain.CurrentCollectibleGeneration;
            long t0 = EditorSession.PlayPerfNow();
            Undo.FlushDirtiness();
            InvokeDomainUnloadHandlers(oldContext);
            var captured = CaptureAndEvictDomainAssets(oldContext);
            double msAssets = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            StripAllDomainDelegates(oldContext);
            double msDelegates = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            pinnedByNativeCallbacks = Unbound.NativeCallbackRoots.HasPInvokeDelegates(oldContext);
            MainThreadContext.Instance.DeactivateDomainGeneration(oldGeneration);
            ClearDomainState(oldContext);
            double msClear = EditorSession.PlayPerfMs(t0);
            NativeInput.ResetForDomainReload();
            Unbound.Runtime.Jobs.TransformAccessArrayData.ClearDomainState(oldGeneration);
            Unbound.MonoGCHandle.ClearDomainTargets(oldGeneration);
            weak = GameDomain.UnloadCurrent();
            EditorSession.PlayPerfLog($"CaptureAndEvict assets={msAssets:F1}ms delegates={msDelegates:F1}ms clearState={msClear:F1}ms");
            return captured;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool WaitForUnload(WeakReference weak, out int passes)
        {
            passes = 0;
            if (weak == null) return true;
            // In interactive Edit sessions, cap GC passes tightly (3 passes = up to 6 blocking Gen2 GCs)
            // because complex projects with active native/package singletons can otherwise burn
            // nearly a full second spinning when a domain cannot collect yet. Non-interactive
            // startup reload keeps the full 10-pass budget.
            int maxPasses = EditorSession.InteractiveEditMode ? 3 : 10;
            for (int i = 0; i < maxPasses && weak.IsAlive; i++)
            {
                passes = i + 1;
                MainThreadContext.Instance.RemoveStaleCollectibleItems();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (!weak.IsAlive) break;
                MainThreadContext.Instance.RemoveStaleCollectibleItems();
                GC.Collect();
            }
            return !weak.IsAlive;
        }

        static List<CapturedAsset> CaptureAndEvictDomainAssets(AssemblyLoadContext oldContext)
        {
            var captured = new List<CapturedAsset>();
            var domainGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loadedFiles = new List<LoadedFile>(AssetDatabaseRuntime.LoadedFiles());
            var evictedObjects = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            var partialSubAssetEvictions = new Dictionary<string, (LoadedFile File, List<long> FileIds)>(StringComparer.OrdinalIgnoreCase);
            var clipsToReset = new List<(LoadedFile File, AnimationClip Clip)>();

            foreach (var file in loadedFiles)
            {
                if (file == null || string.IsNullOrEmpty(file.Guid)) continue;
                ClassifyFileForDomainReload(file, oldContext, domainGuids, evictedObjects, partialSubAssetEvictions, clipsToReset);
            }
            foreach (var guid in AssetDatabase.CreatedGuidsForDomain(oldContext))
            {
                partialSubAssetEvictions.Remove(guid);
                if (domainGuids.Add(guid))
                    AddFileObjects(AssetDatabaseRuntime.LoadedOrNull(guid), evictedObjects);
            }

            // Expand to a fixed point so no retained pure-engine asset (e.g. a Material or prefab
            // referencing an actually evicted asset) stays cached with a destroyed reference.
            bool expanded = evictedObjects.Count > 0;
            while (expanded)
            {
                expanded = false;
                foreach (var file in loadedFiles)
                {
                    if (file == null || string.IsNullOrEmpty(file.Guid) || domainGuids.Contains(file.Guid)) continue;
                    bool refsEvicted;
                    if (partialSubAssetEvictions.TryGetValue(file.Guid, out var partial))
                    {
                        var retained = CollectNonEvictedObjects(file, partial.FileIds);
                        refsEvicted = AssetDatabaseRuntime.Reachability.ObjectsReferenceAny(retained, evictedObjects);
                    }
                    else
                    {
                        refsEvicted = AssetDatabaseRuntime.Reachability.FileReferencesAny(file, evictedObjects);
                    }
                    if (!refsEvicted) continue;
                    partialSubAssetEvictions.Remove(file.Guid);
                    domainGuids.Add(file.Guid);
                    AddFileObjects(file, evictedObjects);
                    expanded = true;
                }
            }

            // Pass 1: capture dirty/created assets while all referenced objects are still live so
            // YAML serialization resolves their asset GUID/fileID locations.
            foreach (var guid in domainGuids)
            {
                var file = AssetDatabaseRuntime.LoadedOrNull(guid);
                if (AssetDatabase.IsCreated(guid))
                {
                    if (AssetDatabase.TryCaptureCreated(guid, out var path, out var yaml, out var mainFileId, out var unsaved,
                            out var mainRemoved, out var addedFileIds, out var dirty))
                    {
                        var entry = new CapturedAsset
                        {
                            Guid = guid,
                            Path = path,
                            Yaml = yaml,
                            MainFileId = mainFileId,
                            Created = true,
                            Unsaved = unsaved,
                            MainRemoved = mainRemoved,
                            AddedFileIds = addedFileIds,
                        };
                        entry.Dirty.AddRange(dirty);
                        captured.Add(entry);
                    }
                }
                else if (file != null)
                {
                    var info = Native.IsReady ? AssetDatabaseRuntime.Info(guid) : null;
                    if (info != null && !string.IsNullOrEmpty(info.File) && !AssetDatabase.IsImmutablePackagePath(info.Path))
                    {
                        var entry = CaptureExistingDirtyAsset(guid, file, info.Kind, info.File, info.Path, info.MainFileId);
                        if (entry != null) captured.Add(entry);
                    }
                }
            }

            // Pass 2: evict every domain and dependent asset after capture completes.
            if (EditorSession.PlayPerfEnabled)
            {
                int directCount = 0;
                var kindCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var g in domainGuids)
                {
                    var f = AssetDatabaseRuntime.LoadedOrNull(g);
                    string k = f?.MainObject?.GetType().Name ?? "null";
                    kindCounts[k] = kindCounts.TryGetValue(k, out int c) ? c + 1 : 1;
                    if (f != null && ContainsDomainObjects(f, oldContext)) directCount++;
                }
                var top = new List<string>();
                foreach (var kv in kindCounts) top.Add($"{kv.Key}:{kv.Value}");
                top.Sort(StringComparer.Ordinal);
                EditorSession.PlayPerfLog($"EvictDomainAssets loaded={loadedFiles.Count} direct={directCount} partialSub={partialSubAssetEvictions.Count} resetClips={clipsToReset.Count} totalEvicted={domainGuids.Count} kinds=[{string.Join(",", top)}]");
            }
            for (int i = 0; i < clipsToReset.Count; i++)
            {
                var (file, clip) = clipsToReset[i];
                if (!domainGuids.Contains(file.Guid))
                    clip.ResetResolvableDomainBindings(oldContext);
            }
            foreach (var kv in partialSubAssetEvictions)
                if (!domainGuids.Contains(kv.Key))
                    AssetDatabaseRuntime.EvictDomainSubAssetsForDomainReload(kv.Value.File, kv.Value.FileIds);
            foreach (var guid in domainGuids)
                AssetDatabase.RemoveCreatedForDomainReload(guid);
            AssetDatabaseRuntime.EvictForDomainReloadBatch(domainGuids);
            AssetDatabaseRuntime.EvictStrayDomainObjectsForDomainReload(oldContext);

            return captured;
        }

        static void ClassifyFileForDomainReload(
            LoadedFile file,
            AssemblyLoadContext oldContext,
            HashSet<string> domainGuids,
            HashSet<Object> evictedObjects,
            Dictionary<string, (LoadedFile File, List<long> FileIds)> partialSubAssetEvictions,
            List<(LoadedFile File, AnimationClip Clip)> clipsToReset)
        {
            if (oldContext == null) return;
            bool isCreatedOrDirty = AssetDatabase.IsCreated(file.Guid) || HasDirtyObject(file);
            bool mainHoldsDirect = file.MainObject is not null && HoldsNonResettableDomainReference(file.MainObject, oldContext, isCreatedOrDirty);
            List<long> domainSubIds = null;
            HashSet<Object> domainSubObjs = null;
            List<AnimationClip> resettableClips = null;

            if (file.MainObject is AnimationClip mainClip && !isCreatedOrDirty
                && mainClip.HoldsDomainReference(oldContext) && !mainClip.HasNonResolvableDomainReference(oldContext))
                (resettableClips ??= new List<AnimationClip>()).Add(mainClip);

            foreach (var pair in file.Objects)
            {
                var obj = pair.Value;
                if (obj is null) continue;
                if (obj is AnimationClip clip && !isCreatedOrDirty
                    && clip.HoldsDomainReference(oldContext) && !clip.HasNonResolvableDomainReference(oldContext))
                {
                    if (!ReferenceEquals(clip, file.MainObject))
                        (resettableClips ??= new List<AnimationClip>()).Add(clip);
                    continue;
                }
                if (HoldsNonResettableDomainReference(obj, oldContext, isCreatedOrDirty))
                {
                    if (ReferenceEquals(obj, file.MainObject))
                    {
                        mainHoldsDirect = true;
                        break;
                    }
                    (domainSubIds ??= new List<long>()).Add(pair.Key);
                    (domainSubObjs ??= new HashSet<Object>(ReferenceEqualityComparer.Instance)).Add(obj);
                }
            }

            if (mainHoldsDirect)
            {
                domainGuids.Add(file.Guid);
                AddFileObjects(file, evictedObjects);
                return;
            }

            if (domainSubIds != null)
            {
                // Only surgically evict domain sub-assets (e.g. .shadergraph ShaderGraphMetadata)
                // when the file is clean, has a pure-engine MainObject, and none of the surviving
                // pure-engine objects reference the evicted sub-assets or any old-domain object.
                if (!isCreatedOrDirty && file.MainObject is not null)
                {
                    var retained = CollectNonEvictedObjects(file, domainSubIds);
                    if (!AssetDatabaseRuntime.Reachability.ObjectsReferenceAny(retained, domainSubObjs)
                        && !AssetDatabaseRuntime.Reachability.ObjectsHoldDomainReference(retained, oldContext))
                    {
                        partialSubAssetEvictions[file.Guid] = (file, domainSubIds);
                        foreach (var obj in domainSubObjs) evictedObjects.Add(obj);
                        if (resettableClips != null)
                            for (int i = 0; i < resettableClips.Count; i++)
                                clipsToReset.Add((file, resettableClips[i]));
                        return;
                    }
                }
                domainGuids.Add(file.Guid);
                AddFileObjects(file, evictedObjects);
                return;
            }

            if (resettableClips != null)
                for (int i = 0; i < resettableClips.Count; i++)
                    clipsToReset.Add((file, resettableClips[i]));
        }

        static bool HasDirtyObject(LoadedFile file)
        {
            if (file.MainObject is not null && EditorUtility.IsDirty(file.MainObject)) return true;
            foreach (var obj in file.Objects.Values)
                if (obj is not null && EditorUtility.IsDirty(obj)) return true;
            return false;
        }

        static List<Object> CollectNonEvictedObjects(LoadedFile file, List<long> evictedSubIds)
        {
            var excluded = evictedSubIds.Count > 4 ? new HashSet<long>(evictedSubIds) : null;
            var result = new List<Object>(file.Objects.Count + 1);
            foreach (var pair in file.Objects)
            {
                if (pair.Value is null) continue;
                if (excluded != null ? excluded.Contains(pair.Key) : evictedSubIds.Contains(pair.Key)) continue;
                result.Add(pair.Value);
            }
            if (file.MainObject is not null && !result.Contains(file.MainObject))
                result.Add(file.MainObject);
            return result;
        }

        static bool HoldsNonResettableDomainReference(Object obj, AssemblyLoadContext oldContext, bool isCreatedOrDirty) =>
            GameDomain.BelongsTo(obj.GetType(), oldContext)
            || (obj is MonoScript ms && ms.HoldsDomainType(oldContext))
            || (obj is AnimationClip clip && (isCreatedOrDirty ? clip.HoldsDomainReference(oldContext) : clip.HasNonResolvableDomainReference(oldContext)));

        static void AddFileObjects(LoadedFile file, HashSet<Object> into)
        {
            if (file == null) return;
            if (file.MainObject is not null) into.Add(file.MainObject);
            foreach (var obj in file.Objects.Values)
                if (obj is not null) into.Add(obj);
        }

        internal static CapturedAsset CaptureExistingDirtyAsset(string guid, LoadedFile file, string kind, string filePath, string assetPath, long mainFileId)
        {
            var dirtyObjects = new List<Object>();
            foreach (var obj in file.Objects.Values)
                if (obj != null && EditorUtility.IsDirty(obj) && AssetFiles.Saved(obj, out _))
                    dirtyObjects.Add(obj);
            if (dirtyObjects.Count == 0) return null;
            if (kind != "yaml")
            {
                Debug.LogWarning($"Unbound: dirty {kind} asset '{assetPath}' from the Edit-mode startup import is not preserved across the Play domain reload.");
                return null;
            }
            if (AssetFiles.SerializeYaml(filePath, assetPath, file, dirtyObjects, forDomainReload: true) is not { } yaml)
                return null;
            var entry = new CapturedAsset
            {
                Guid = guid,
                Path = assetPath,
                Yaml = yaml,
                MainFileId = mainFileId,
                Created = false,
            };
            foreach (var pair in file.Objects)
                if (pair.Value != null && EditorUtility.IsDirty(pair.Value))
                    entry.Dirty.Add((pair.Key, EditorUtility.GetDirtyCount(pair.Value)));
            return entry;
        }

        static bool ContainsDomainObjects(LoadedFile file, AssemblyLoadContext oldContext)
        {
            if (file.MainObject is not null && HoldsDomainReference(file.MainObject, oldContext))
                return true;
            foreach (var obj in file.Objects.Values)
                if (obj is not null && HoldsDomainReference(obj, oldContext)) return true;
            return false;
        }

        static bool HoldsDomainReference(Object obj, AssemblyLoadContext oldContext) =>
            GameDomain.BelongsTo(obj.GetType(), oldContext)
            || (obj is MonoScript ms && ms.HoldsDomainType(oldContext))
            || (obj is AnimationClip clip && clip.HoldsDomainReference(oldContext));

        /// <summary>Optional callback installed by the host (e.g. <c>EditorGuiNativeBridge</c>)
        /// to release cached custom <see cref="Editor"/> instances, drawer type tables, and preview
        /// scenes before <see cref="WaitForUnload"/> runs GC.</summary>
        internal static Action ClearHostDomainCaches;

        internal static void ClearDomainState(AssemblyLoadContext oldContext)
        {
            ClearHostDomainCaches?.Invoke();
            AssetImporter.EvictDomainImporters(oldContext);
            ResourcesAPI.ResetForDomainReload();
            AsyncReadbacks.ResetForDomainReload();
            RenderPipelineManager.ResetForDomainReload();
            RenderTexture.ReleaseTemporariesForDomainReload();
            GraphicsSettings.ResetForDomainReload(oldContext);
            QualitySettings.ClearPipelineCache();
            PlayerSettings.ClearPreloadedCache();
            EditorBuildSettings.EvictDomainConfigObjects(oldContext);
            Undo.ClearForDomainReload();
            Selection.EvictDomainObjects(oldContext);
            EditorWindow.ClearDomainState(oldContext);
            InspectorWindow.ClearDomainState();
            ActiveEditorTracker.ClearDomainState();
            Unbound.Editor.EditModeView.DisposeBackingSceneView();
            SceneView.ClearDomainState();
            SceneViewGrid.ResetDomainState();
            UnityEditor.SceneManagement.StageNavigationManager.ClearDomainState(oldContext);
            UnityEditor.EditorTools.EditorToolManager.ClearDomainState(oldContext);
            UnityEditor.EditorTools.EditorToolUtility.ClearDomainCaches();
            #pragma warning disable 618
            UnityEditor.AI.NavMeshBuilder.Cancel();
            #pragma warning restore 618
            Tools.ClearDomainState();
            UnityEditorInternal.InternalEditorUtility.ClearDomainState();
            L10n.ClearDomainCaches();
            EditorGUIUtility.CleanupDomainReloadResources();
            GUIUtility.ResetEditorScreenPointOffset();
            SceneRegistry.EvictDomainComponents(oldContext);
            Destruction.EvictDomainObjects(oldContext);
            Lifecycle.RemoveDomainBehaviours(oldContext);
            ObjectRegistry.UnregisterDomainObjects(oldContext);
            FrameBuilder.ClearDomainState();

            AssetPostprocessing.ClearDomainCaches(oldContext);
            ModelMaterialImport.ClearDomainCache();
            ScriptedImports.ClearDomainCache();
            EditorInitialization.ClearDomainCaches();
            RuntimeInitializers.ClearDomainCaches();
            EditorApplication.ClearScriptReloadRequest();
            TypeCache.Clear();
            Menu.Clear();
            CustomEditorAttributes.ClearForDomainReload();
            ImportedPrefabDocuments.ClearCache();
            EditorUtility.ClearTypeCaches();
            PostprocessBuildPlayer.ClearForDomainReload();
            EditorSession.ClearDomainCaches();
            HierarchyPostprocessing.ClearDomainCaches();
            CompilationPipeline.ClearDomainCaches();
            UnityEditor.Scripting.ScriptCompilation.EditorCompilationInterface.ClearDomainState();
            AssetDatabaseRuntime.Reachability.ClearCaches();
            Unbound.MonoEnumNames.ClearCache();
            ClassCoverage.ClearCache();
            Unity.Properties.Internal.PropertyBagStore.ClearDomainCaches(oldContext);
            Unity.Properties.TypeUtility.ClearDomainCaches(oldContext);
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.ClearDomainCaches();
            UnityEngine.EnumDataUtility.ClearCache();
            MaterialValidation.ClearCache();
            ReaderFieldSchema.ClearCache();
            UnityEditor.Rendering.RenderPipelineEditorUtility.ClearCache();
            DrawerDispatch.ClearDomainCaches();
            ObjectNames.ClearCache();
            AssetPreview.ClearTypeThumbnailCache();
            EditorGUIUtility.ClearDomainState();
            ObjectChangeEvents.ClearPendingForDomainReload();
            Unbound.UIElements.UxmlTypeIndex.ClearDomainCaches();
            UnityEngine.UIElements.UxmlSerializedDataUtility.ClearDomainCaches(oldContext);
            Unbound.UIElements.UxmlBuilder.ClearDomainCaches();
            UnityEngine.UIElements.EventDispatcher.ClearEditorDispatcher();
            // Release Marshal.GetFunctionPointerForDelegate roots (e.g. Burst / managed pointers)
            // while keeping [DllImport] P/Invoke callback roots pinned in NativeCallbackRoots so
            // native plugins that remain loaded across domain reloads never call freed thunks.
            Unbound.NativeCallbackRoots.RemoveMarshalDelegates(oldContext);
            Unbound.MonoMarshal.RemoveDomainDelegates(oldContext);
            PlayerLoopDriver.ResetForDomainReload(oldContext);
            UnityEngine.InputForUI.EventProvider.ClearDomainState(oldContext);
            UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.ClearDomainState(oldContext);
            UnityEngine.UIElements.UIElementsUtility.ClearContainerStack();
            UnityEditorInternal.SpriteMaskUtility.ClearDomainState();
            AnnotationWindow.ClearDomainState();
            UnityEditor.TerrainTools.PaintDetailsToolUtility.ClearDomainState();
            UnityEngine.TerrainTools.PaintContext.ClearDomainState();
            UnityEngine.TerrainTools.TerrainPaintUtility.ClearDomainState();
            UnityEditor.TerrainTools.TerrainPaintUtilityEditor.ClearDomainState();
            UnityEditor.TerrainTools.PaintTreesDetailsContext.ClearDomainState();
            UnityEditor.DetailWizardSharedStyles.ClearDomainState();
            UnityEditor.TerrainLayerInspector.ClearDomainState();
            global::PreviewGUI.ClearDomainState();
            UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.ClearDomainState();
            Unity.Profiling.Memory.MemoryProfiler.ClearDomainState();
            Unity.CodeEditor.CodeEditor.ClearDomainState(oldContext);
            UnityEditor.Remote.GenericRemote.ClearDomainState(oldContext);
            UnityEditor.PackageManager.UI.PackageManagerExtensions.ClearDomainState(oldContext);
            UnityEngine.Transform.SyncJobs();
            Unbound.Runtime.TransformWorldNative.DrainLeakedHeaders();
            Unbound.Runtime.Jobs.JobSystem.ClearDomainState(oldContext);
            UnityEngine.UIElements.ConverterGroups.ClearDomainCaches(oldContext);
            Unity.Properties.TypeConversion.ClearDomainCaches(oldContext);
            UnityEngine.UIElements.UxmlDescriptionCache.ClearDomainCaches(oldContext);
            UnityEngine.UIElements.VisualElement.ClearDomainCaches(oldContext);
            UnityEngine.UIElements.UaDataBindingSystem.ClearDomainCaches(oldContext);
            EditorIcons.ClearDomainCaches();
            UnityEditorInternal.InternalEditorUtility.ClearExpandedDomainTypes(oldContext);
            UnityEditor.Presets.Preset.ResetDefaultsCache();
            Progress.ClearDomainState(oldContext);
            ClipSampling.ClearDomainCaches();
            PoseWriter.ClearDomainCaches();
            AnimationEvents.ClearDomainCaches();
            AnimatorPlayer.ClearDomainCaches();
            Unbound.Runtime.Humanoid.AnimatorHuman.ClearDomainCaches();
            MoveCallbacks.ClearDomainCaches();
            HashedBindings.ClearDomainCaches();
            AudioFilters.ClearDomainState(oldContext);
            AudioSystem.ClearDomainState();
            EditorGUI.ClearDomainCaches();
            UnityEditor.UIElements.Bindings.SerializedObjectBindingContext.ClearDomainCaches(oldContext);
            PrefabContents.ClearDomainCaches();
            UnityEditor.ShortcutManagement.ContextManager.ClearDomainCaches();
            MaterialEditor.ClearDomainState(oldContext);
            SerializedProperty.ClearDomainCaches();
            RealtimeGI.ClearDomainState();
            RenderSettings.ClearDomainState();
            Camera.ClearDomainState();
            TilemapSystem.ClearDomainState();
            CanvasSystem.ClearDomainState();
            ObjectDispatch.ClearDomainState(oldContext);
            SendMouseEvents.Reset();
            UnityEngine.VFX.VFXManager.ClearDomainState();
            GuiDispatch.ClearDomainState(oldContext);
            Coroutines.ClearDomainState(oldContext);
            UnityEngine.UIElements.UIElementsRuntimeUtility.ClearDomainState(oldContext);
            Unbound.UIElements.PanelRendering.ClearDomainState();
            UnityEditor.Networking.PlayerConnection.EditorConnection.ClearDomainState(oldContext);
            UnityEngine.Networking.PlayerConnection.PlayerConnection.ClearDomainState(oldContext);
            Gizmos.EvictDomainScripts(oldContext);
            PhysicsWorld.ClearDomainCaches();
            #pragma warning disable 618
            UnityEngine.SocialPlatforms.ActivePlatform.ClearDomainState(oldContext);
            #pragma warning restore 618
            ParticleSystemManager.ClearDomainState();
            TrailRenderer.ClearDomainState();
            ClearTypeDescriptorCaches(oldContext);
            ClearBinaryFormatterCaches(oldContext);
            ClearConcurrentBagTypeThreadLocals(oldContext);
        }

        /// <summary>Breaks the .NET <c>ConcurrentBag&lt;Type&gt;</c> / <c>ThreadLocal&lt;T&gt;</c>
        /// cycle where a collectible domain type stores a static <c>ConcurrentBag&lt;Type&gt;</c>
        /// containing domain <see cref="Type"/>s: the non-collectible <c>[ThreadStatic]</c>
        /// <c>ts_slotArray</c> on <c>ThreadLocal&lt;WorkStealingQueue&lt;Type&gt;&gt;</c> otherwise
        /// pins the queue's <c>Type[]</c>, which pins the <c>LoaderAllocator</c>, preventing the
        /// <c>ThreadLocal</c> from ever finalizing.</summary>
        static void ClearConcurrentBagTypeThreadLocals(AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            const BindingFlags k_AllInst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            const BindingFlags k_AllStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var queueOpen = typeof(System.Collections.Concurrent.ConcurrentBag<Type>).GetNestedType("WorkStealingQueue", BindingFlags.NonPublic);
            if (queueOpen == null) return;
            var queueType = queueOpen.IsGenericTypeDefinition ? queueOpen.MakeGenericType(typeof(Type)) : queueOpen;
            var tlType = typeof(System.Threading.ThreadLocal<>).MakeGenericType(queueType);
            var slotArray = tlType.GetField("ts_slotArray", k_AllStatic)?.GetValue(null) as Array;
            if (slotArray == null || slotArray.Length == 0) return;

            var lsvValueField = slotArray.GetType().GetElementType()?.GetField("Value", k_AllInst);
            var lsType = lsvValueField?.FieldType;
            var lsValueField = lsType?.GetField("_value", k_AllInst);
            var lsNextField = lsType?.GetField("_next", k_AllInst);
            var lsPrevField = lsType?.GetField("_previous", k_AllInst);
            var qArrayField = queueType.GetField("_array", k_AllInst);
            var qNextField = queueType.GetField("_nextQueue", k_AllInst);
            if (lsvValueField == null || lsValueField == null || qArrayField == null) return;

            var visitedQueues = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var visitedSlots = new HashSet<object>(ReferenceEqualityComparer.Instance);
            void ScrubQueue(object queue)
            {
                for (var q = queue; q != null && visitedQueues.Add(q); q = qNextField?.GetValue(q))
                {
                    if (qArrayField.GetValue(q) is Type[] arr)
                    {
                        for (int j = 0; j < arr.Length; j++)
                            if (arr[j] != null && GameDomain.BelongsTo(arr[j], oldContext))
                                arr[j] = null;
                    }
                }
            }
            void ScrubSlotChain(object slot)
            {
                if (slot == null || !visitedSlots.Add(slot)) return;
                ScrubQueue(lsValueField.GetValue(slot));
                if (lsNextField != null) ScrubSlotChain(lsNextField.GetValue(slot));
                if (lsPrevField != null) ScrubSlotChain(lsPrevField.GetValue(slot));
            }

            for (int i = 0; i < slotArray.Length; i++)
            {
                var lsv = slotArray.GetValue(i);
                if (lsv == null) continue;
                ScrubSlotChain(lsvValueField.GetValue(lsv));
            }
        }

        /// <summary>Evicts collectible-domain <see cref="Type"/> keys and cached entries from .NET's
        /// <c>System.Runtime.Serialization.Formatters</c> static caches (<c>BinaryFormatter</c>,
        /// <c>SerializationEventsCache</c>, <c>NameCache</c>, <c>FormatterServices</c>), which
        /// otherwise retain strong <see cref="Type"/> references across collectible domain reloads
        /// when game or package code uses <c>BinaryFormatter</c>.</summary>
        internal static void ClearBinaryFormatterCaches(AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            const BindingFlags k_Static = BindingFlags.Static | BindingFlags.NonPublic;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var asmName = asm.GetName().Name;
                if (!string.Equals(asmName, "System.Runtime.Serialization.Formatters", StringComparison.Ordinal))
                    continue;

                var bfType = asm.GetType("System.Runtime.Serialization.Formatters.Binary.BinaryFormatter");
                if (bfType != null)
                    EvictDomainKeysFromDictionary(bfType.GetField("s_typeNameCache", k_Static)?.GetValue(null) as System.Collections.IDictionary, oldContext, lockSyncRoot: false);

                var eventsCacheType = asm.GetType("System.Runtime.Serialization.SerializationEventsCache");
                if (eventsCacheType != null)
                    EvictDomainKeysFromDictionary(eventsCacheType.GetField("s_cache", k_Static)?.GetValue(null) as System.Collections.IDictionary, oldContext, lockSyncRoot: false);

                var nameCacheType = asm.GetType("System.Runtime.Serialization.Formatters.Binary.NameCache");
                var nameCacheTable = nameCacheType?.GetField("s_ht", k_Static)?.GetValue(null) as System.Collections.IDictionary;
                if (nameCacheTable != null && nameCacheTable.Count > 0)
                {
                    Type lastValType = null;
                    FieldInfo cachedTypeField = null;
                    List<object> stale = null;
                    foreach (System.Collections.DictionaryEntry entry in nameCacheTable)
                    {
                        var val = entry.Value;
                        if (val == null) continue;
                        if (val is Type directType)
                        {
                            if (GameDomain.BelongsTo(directType, oldContext))
                                (stale ??= new List<object>()).Add(entry.Key);
                            continue;
                        }
                        var valType = val.GetType();
                        if (valType != lastValType)
                        {
                            lastValType = valType;
                            cachedTypeField = valType.GetField("Type", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        }
                        if (cachedTypeField?.GetValue(val) is Type cachedType && GameDomain.BelongsTo(cachedType, oldContext))
                            (stale ??= new List<object>()).Add(entry.Key);
                    }
                    if (stale != null)
                        foreach (var key in stale) nameCacheTable.Remove(key);
                }

                var formatterServices = asm.GetType("System.Runtime.Serialization.FormatterServices");
                var memberTable = formatterServices?.GetField("s_memberInfoTable", k_Static)?.GetValue(null) as System.Collections.IDictionary;
                if (memberTable != null && memberTable.Count > 0)
                {
                    FieldInfo memberTypeField = null;
                    List<object> stale = null;
                    foreach (var key in memberTable.Keys)
                    {
                        if (key == null) continue;
                        memberTypeField ??= key.GetType().GetField("_memberType", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        if (memberTypeField?.GetValue(key) is Type t && GameDomain.BelongsTo(t, oldContext))
                            (stale ??= new List<object>()).Add(key);
                    }
                    if (stale != null)
                        foreach (var key in stale) memberTable.Remove(key);
                }
                break;
            }
        }

        /// <summary>Evicts collectible-domain <see cref="Type"/> keys from .NET's
        /// <see cref="System.ComponentModel.TypeDescriptor"/> and
        /// <c>ReflectTypeDescriptionProvider</c> caches, which retain strong <see cref="Type"/>
        /// keys even after <see cref="System.ComponentModel.TypeDescriptor.Refresh(Assembly)"/>.</summary>
        static void ClearTypeDescriptorCaches(AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            foreach (var asm in oldContext.Assemblies)
                System.ComponentModel.TypeDescriptor.Refresh(asm);

            const BindingFlags k_Static = BindingFlags.Static | BindingFlags.NonPublic;
            var td = typeof(System.ComponentModel.TypeDescriptor);
            EvictDomainKeysFromDictionary(td.GetField("s_providerTypeTable", k_Static)?.GetValue(null) as System.Collections.IDictionary, oldContext, lockSyncRoot: false);
            EvictDomainKeysFromDictionary(td.GetField("s_defaultProviderInitialized", k_Static)?.GetValue(null) as System.Collections.IDictionary, oldContext, lockSyncRoot: false);

            var reflectProvider = td.Assembly.GetType("System.ComponentModel.ReflectTypeDescriptionProvider");
            if (reflectProvider != null)
            {
                foreach (var name in s_ReflectProviderCacheFields)
                    EvictDomainKeysFromDictionary(reflectProvider.GetField(name, k_Static)?.GetValue(null) as System.Collections.IDictionary, oldContext, lockSyncRoot: true);
                var typeDataField = reflectProvider.GetField("_typeData", BindingFlags.Instance | BindingFlags.NonPublic);
                var providerTable = td.GetField("s_providerTable", k_Static)?.GetValue(null) as System.Collections.IDictionary;
                if (typeDataField != null && providerTable != null)
                {
                    List<object> nodes = null;
                    lock (providerTable.SyncRoot)
                    {
                        foreach (System.Collections.DictionaryEntry entry in providerTable)
                            if (entry.Value != null) (nodes ??= new List<object>()).Add(entry.Value);
                    }
                    if (nodes != null)
                    {
                        foreach (var head in nodes)
                        {
                            for (var node = head; node != null; )
                            {
                                var nt = node.GetType();
                                var provider = nt.GetField("Provider", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(node);
                                if (provider != null && reflectProvider.IsInstanceOfType(provider))
                                    EvictDomainKeysFromDictionary(typeDataField.GetValue(provider) as System.Collections.IDictionary, oldContext, lockSyncRoot: true);
                                node = nt.GetField("Next", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(node);
                            }
                        }
                    }
                }
            }
        }

        static readonly string[] s_ReflectProviderCacheFields =
        {
            "s_editorTables",
            "s_propertyCache",
            "s_eventCache",
            "s_attributeCache",
            "s_extendedPropertyCache",
        };

        static void EvictDomainKeysFromDictionary(System.Collections.IDictionary dict, AssemblyLoadContext oldContext, bool lockSyncRoot)
        {
            if (dict == null || dict.Count == 0) return;
            void Evict()
            {
                List<object> stale = null;
                foreach (var key in dict.Keys)
                    if (key is Type t && GameDomain.BelongsTo(t, oldContext))
                        (stale ??= new List<object>()).Add(key);
                if (stale != null)
                    foreach (var key in stale) dict.Remove(key);
            }
            if (lockSyncRoot && dict is System.Collections.Hashtable) lock (dict.SyncRoot) Evict();
            else Evict();
        }

        /// <summary>Invokes and removes <see cref="AppDomain.DomainUnload"/> handlers registered by
        /// <paramref name="oldContext"/> before domain assets and native callback handles are torn
        /// down, matching Unity's AppDomain unload contract so native-plugin wrappers can release
        /// unmanaged singletons, threads, and callbacks cleanly across reloads.</summary>
        static void InvokeDomainUnloadHandlers(AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            var domain = AppDomain.CurrentDomain;
            var field = typeof(AppDomain).GetField(nameof(AppDomain.DomainUnload),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field?.GetValue(domain) is not EventHandler current) return;
            foreach (var item in current.GetInvocationList())
            {
                if (item is not EventHandler handler || !GameDomain.BelongsTo(handler, oldContext))
                    continue;
                domain.DomainUnload -= handler;
                try { handler(domain, EventArgs.Empty); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        internal static void StripAllDomainDelegates(AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            // Reset non-null-default delegate holders before generic static stripping so they
            // return to their built-in default delegates instead of null.
            if (GameDomain.BelongsTo(Lightmapping.GetAdditionalBakeDelegate(), oldContext))
                Lightmapping.ResetAdditionalBakeDelegate();
            if (GameDomain.BelongsTo(UnityEngine.Experimental.GlobalIllumination.Lightmapping.GetDelegate(), oldContext))
                UnityEngine.Experimental.GlobalIllumination.Lightmapping.ResetDelegate();
            foreach (var type in s_DelegateOwners)
                StripStaticDelegates(type, oldContext);
            EditorCompilationInterface.ClearDomainDelegates(oldContext);
            BeforeRenderHelper.RemoveDomainCallbacks(oldContext);
            UnityEditor.MPE.ChannelService.RemoveDomainHandlers(oldContext);
            EditorApplication.RemoveDomainDelayedCallbacks(oldContext);
            UnityEditor.Connect.UnityConnect.RemoveDomainDelegates(oldContext);
            Toolbar.RemoveDomainSubToolbars(oldContext);
            StageNavigationManager.RemoveDomainDelegates(oldContext);
            UnityEngine.TextCore.Text.TextEventManager.RemoveDomainDelegates(oldContext);
            UnityEngine.TerrainTools.PaintContext.RemoveDomainDelegates(oldContext);
            StripInstanceDelegates(CloudProjectSettingsEventManager.instance, oldContext);
            Unbound.MonoAppDomain.RemoveDomainHandlers(oldContext);
            StripInstanceDelegates(AppDomain.CurrentDomain, oldContext);
            StripInstanceDelegates(AssemblyLoadContext.Default, oldContext);
            DragAndDrop.ClearDropHandlers();
            DragAndDrop.PrepareStartDrag();
        }

        static void StripInstanceDelegates(object target, AssemblyLoadContext oldContext)
        {
            if (target == null) return;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var type = target.GetType(); type != null && type != typeof(object); type = type.BaseType)
            {
                foreach (var field in type.GetFields(flags))
                {
                    if (field.IsInitOnly || !typeof(Delegate).IsAssignableFrom(field.FieldType)) continue;
                    if (field.GetValue(target) is not Delegate current) continue;
                    var ev = type.GetEvent(field.Name, flags);
                    if (ev != null && ev.RemoveMethod != null)
                    {
                        foreach (var item in current.GetInvocationList())
                            if (GameDomain.BelongsTo(item, oldContext))
                                ev.RemoveEventHandler(target, item);
                        continue;
                    }
                    Delegate kept = null;
                    bool changed = false;
                    foreach (var item in current.GetInvocationList())
                    {
                        if (GameDomain.BelongsTo(item, oldContext)) { changed = true; continue; }
                        kept = Delegate.Combine(kept, item);
                    }
                    if (changed) field.SetValue(target, kept);
                }
            }
        }

        static void StripStaticDelegates(Type owner, AssemblyLoadContext oldContext)
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (var field in owner.GetFields(flags))
            {
                if (field.IsInitOnly || !typeof(Delegate).IsAssignableFrom(field.FieldType)) continue;
                if (field.GetValue(null) is not Delegate current) continue;
                Delegate kept = null;
                bool changed = false;
                foreach (var item in current.GetInvocationList())
                {
                    if (GameDomain.BelongsTo(item, oldContext)) { changed = true; continue; }
                    kept = Delegate.Combine(kept, item);
                }
                if (changed) field.SetValue(null, kept);
            }
        }

        internal static void RestoreCapturedAssets(List<CapturedAsset> captured)
        {
            if (captured == null || captured.Count == 0) return;
            foreach (var entry in captured)
            {
                if (entry == null || string.IsNullOrEmpty(entry.Guid) || string.IsNullOrEmpty(entry.Yaml)) continue;
                var docs = ParseYamlDocuments(entry.Yaml);
                var file = AssetDatabaseRuntime.LoadYamlFromDocuments(entry.Guid, entry.Path, entry.MainFileId, docs);
                if (file == null) continue;
                if (entry.Created)
                    AssetDatabase.RestoreCreated(entry.Guid, entry.Path, file, entry.MainFileId, entry.Unsaved, entry.MainRemoved, entry.AddedFileIds);
                foreach (var (fileId, count) in entry.Dirty)
                    if (file.Objects.TryGetValue(fileId, out var obj) && obj != null)
                        EditorUtility.RestoreDirty(obj, count);
            }
        }

        internal static List<YDocument> ParseYamlDocuments(string yaml)
        {
            var result = new List<YDocument>();
            foreach (var d in UnityYamlText.Parse(yaml))
            {
                result.Add(new YDocument
                {
                    FileId = d.FileId,
                    ClassId = d.ClassId,
                    TypeName = d.ClassName,
                    Body = d.Body != null ? d.Body.ToNode() : YNode.Null,
                });
            }
            return result;
        }
    }
}
