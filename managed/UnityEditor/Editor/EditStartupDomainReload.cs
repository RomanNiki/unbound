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
            var captured = CaptureAndEvict(out var weak, out int oldGeneration);
            double msCapture = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            bool collected = WaitForUnload(weak, out int gcPasses);
            double msUnload = EditorSession.PlayPerfMs(t0);
            Unbound.MonoGCHandle.FinishDomainUnload(oldGeneration, freeHandles: collected);
            if (!collected)
                Debug.LogWarning("Unbound: the previous collectible game domain stayed referenced after reload; continuing with a fresh domain.");
            t0 = EditorSession.PlayPerfNow();
            GameDomain.ReloadAfterUnload(collectible: collectible, updatedAssemblies: updatedAssemblies);
            double msReload = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            RestoreCapturedAssets(captured);
            double msRestore = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            try { RenderPipelineManager.ActivateConfiguredPipelineTag(); }
            catch (Exception e) { Debug.LogException(e); }
            double msPipe = EditorSession.PlayPerfMs(t0);
            EditorSession.PlayPerfLog($"ReloadInProcess total={EditorSession.PlayPerfMs(tAll):F1}ms captureEvict={msCapture:F1}ms waitUnload={msUnload:F1}ms(collected={collected},passes={gcPasses}) domainLoad={msReload:F1}ms restoreAssets={msRestore:F1}ms(n={captured.Count}) pipeTag={msPipe:F1}ms");
            return collected;
        }

        /// <summary>Runs in a non-inlined frame so no local variable holding <c>oldContext</c> or
        /// old-domain objects survives on the caller's stack when <see cref="WaitForUnload"/> runs GC.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static List<CapturedAsset> CaptureAndEvict(out WeakReference weak, out int oldGeneration)
        {
            var oldContext = GameDomain.CurrentContext;
            oldGeneration = GameDomain.CurrentCollectibleGeneration;
            long t0 = EditorSession.PlayPerfNow();
            Undo.FlushDirtiness();
            var captured = CaptureAndEvictDomainAssets(oldContext);
            double msAssets = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            StripAllDomainDelegates(oldContext);
            double msDelegates = EditorSession.PlayPerfMs(t0);
            t0 = EditorSession.PlayPerfNow();
            ClearDomainState(oldContext);
            double msClear = EditorSession.PlayPerfMs(t0);
            NativeInput.ResetForDomainReload();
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
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (!weak.IsAlive) break;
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

            foreach (var file in loadedFiles)
            {
                if (file == null || string.IsNullOrEmpty(file.Guid)) continue;
                if (ContainsDomainObjects(file, oldContext))
                {
                    domainGuids.Add(file.Guid);
                    AddFileObjects(file, evictedObjects);
                }
            }
            foreach (var guid in AssetDatabase.CreatedGuidsForDomain(oldContext))
            {
                if (domainGuids.Add(guid))
                    AddFileObjects(AssetDatabaseRuntime.LoadedOrNull(guid), evictedObjects);
            }

            // Expand to a fixed point so no retained pure-engine asset (e.g. a Material or prefab
            // referencing an evicted .shadergraph Shader) stays cached with a destroyed reference.
            bool expanded = evictedObjects.Count > 0;
            while (expanded)
            {
                expanded = false;
                foreach (var file in loadedFiles)
                {
                    if (file == null || string.IsNullOrEmpty(file.Guid) || domainGuids.Contains(file.Guid)) continue;
                    if (!AssetDatabaseRuntime.Reachability.FileReferencesAny(file, evictedObjects)) continue;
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
                EditorSession.PlayPerfLog($"EvictDomainAssets loaded={loadedFiles.Count} direct={directCount} totalEvicted={domainGuids.Count} kinds=[{string.Join(",", top)}]");
            }
            foreach (var guid in domainGuids)
                AssetDatabase.RemoveCreatedForDomainReload(guid);
            AssetDatabaseRuntime.EvictForDomainReloadBatch(domainGuids);

            return captured;
        }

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

        internal static void ClearDomainState(AssemblyLoadContext oldContext)
        {
            AssetImporter.EvictDomainImporters(oldContext);
            ResourcesAPI.ResetForDomainReload();
            AsyncReadbacks.ResetForDomainReload();
            RenderPipelineManager.ResetForDomainReload();
            GraphicsSettings.ResetForDomainReload(oldContext);
            QualitySettings.ClearPipelineCache();
            PlayerSettings.ClearPreloadedCache();
            EditorBuildSettings.EvictDomainConfigObjects(oldContext);
            Undo.ClearForDomainReload();
            Selection.EvictDomainObjects(oldContext);
            EditorWindow.ClearDomainState(oldContext);
            InspectorWindow.ClearDomainState();
            ActiveEditorTracker.ClearDomainState();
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
            Unbound.NativeCallbackRoots.RemoveDomainDelegates(oldContext);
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
            EditorGUI.ClearDomainCaches();
            UnityEditor.UIElements.Bindings.SerializedObjectBindingContext.ClearDomainCaches(oldContext);
            PrefabContents.ClearDomainCaches();
            UnityEditor.ShortcutManagement.ContextManager.ClearDomainCaches();
            MaterialEditor.ClearDomainState(oldContext);
            SerializedProperty.ClearDomainCaches();
            Gizmos.EvictDomainScripts(oldContext);
            PhysicsWorld.ClearDomainCaches();
            ClearTypeDescriptorCaches(oldContext);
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
