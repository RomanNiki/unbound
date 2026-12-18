using System;
using System.Collections.Generic;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Internal;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityEditor.SceneManagement
{
    /// <summary>
    /// The Editor's scene management. Scenes open from their files and new untitled scenes are
    /// created as in the Editor; saving writes the scene's file as the Editor does
    /// (<see cref="SceneFiles"/>). Measured in the Unity 6000.0.71f1 Editor
    /// (tests/projects/scenesave): SaveScene writes the scene whether or not it is dirty, a copy
    /// keeps the scene's path, a new path becomes the scene's; SaveScenes and SaveOpenScenes write
    /// only the dirty ones; scripts changing objects do not dirty a scene; in Play mode saving and
    /// MarkSceneDirty throw. The dialog asking to save modified scenes is cancelled with the
    /// batch-mode Editor's assertion, so nothing is saved and the caller is told to stop.
    /// </summary>
    public sealed partial class EditorSceneManager : SceneManager
    {
        public delegate void SceneManagerSetupRestoredCallback(Scene[] scenes);
        public delegate void NewSceneCreatedCallback(Scene scene, NewSceneSetup setup, NewSceneMode mode);
        public delegate void SceneOpeningCallback(string path, OpenSceneMode mode);
        public delegate void SceneOpenedCallback(Scene scene, OpenSceneMode mode);
        public delegate void SceneClosingCallback(Scene scene, bool removingScene);
        public delegate void SceneClosedCallback(Scene scene);
        public delegate void SceneSavingCallback(Scene scene, string path);
        public delegate void SceneSavedCallback(Scene scene);
        public delegate void SceneDirtiedCallback(Scene scene);

        public static event SceneManagerSetupRestoredCallback sceneManagerSetupRestored;
        public static event NewSceneCreatedCallback newSceneCreated;
        public static event SceneOpeningCallback sceneOpening;
        public static event SceneOpenedCallback sceneOpened;
        public static event SceneClosingCallback sceneClosing;
        public static event SceneClosedCallback sceneClosed;
        public static event SceneSavingCallback sceneSaving;
        public static event SceneSavedCallback sceneSaved;
        public static event SceneDirtiedCallback sceneDirtied;
#pragma warning disable CS0067 // Edit mode scene changes are not tracked.
        public static event UnityEngine.Events.UnityAction<Scene, Scene> activeSceneChangedInEditMode;
#pragma warning restore CS0067

        public static bool preventCrossSceneReferences { get; set; } = true;

        public static SceneAsset playModeStartScene { get; set; }

        public static int loadedRootSceneCount => SceneRegistry.Loaded.Count(s => s.IsLoaded);

        [Obsolete("EditorSceneManager.loadedSceneCount has been deprecated. Please use SceneManager.loadedSceneCount (UnityUpgradable) -> [UnityEngine] UnityEngine.SceneManagement.SceneManager.loadedSceneCount")]
        public static new int loadedSceneCount => SceneManager.loadedSceneCount;

        /// <summary>Reorders <paramref name="src"/> before <paramref name="dst"/> in the open scene
        /// list without changing the active scene (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/scenepropuitk).</summary>
        public static void MoveSceneBefore(Scene src, Scene dst) => MoveScene(src, dst, before: true);

        /// <summary>Reorders <paramref name="src"/> after <paramref name="dst"/> in the open scene
        /// list without changing the active scene (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/scenepropuitk).</summary>
        public static void MoveSceneAfter(Scene src, Scene dst) => MoveScene(src, dst, before: false);

        static void MoveScene(Scene src, Scene dst, bool before)
        {
            var srcData = src.Data;
            var dstData = dst.Data;
            if (srcData == null || dstData == null || ReferenceEquals(srcData, dstData)) return;
            var list = SceneRegistry.Loaded;
            int srcIndex = list.IndexOf(srcData);
            int dstIndex = list.IndexOf(dstData);
            if (srcIndex < 0 || dstIndex < 0) return;
            list.RemoveAt(srcIndex);
            dstIndex = list.IndexOf(dstData);
            list.Insert(before ? dstIndex : dstIndex + 1, srcData);
        }

        /// <summary>The preview scenes open: those of prefab contents loaded by script and those
        /// NewPreviewScene made (no editor window, inspector preview or Prefab mode makes one, as
        /// in the batch-mode Editor; measured: tests/projects/scenesave scene-api-rest
        /// preview.count, contents.scene).</summary>
        public static int previewSceneCount => SceneRegistry.PreviewCount;

        /// <summary>A new preview scene: loaded, with no name or path, not among SceneManager's
        /// scenes and not active (measured: tests/projects/scenesave scene-api-rest preview.*).</summary>
        public static Scene NewPreviewScene() => NewPreviewScene(true);

        /// <summary>What the flags allow in the scene (cameras drawing, script events, lights in
        /// global illumination, audio) is not measured: its objects are treated as those of
        /// prefab contents are.</summary>
        internal static Scene NewPreviewScene(bool allocateSceneCullingMask, PreviewSceneFlags previewSceneFlags = PreviewSceneFlags.IsPreviewScene) =>
            new Scene(SceneRegistry.CreatePreview("", "", allocateSceneCullingMask).Handle);

        /// <summary>Closes a preview scene and destroys its objects; prefab contents loaded into
        /// it are no longer contents. False for a scene that is not valid (one closed before);
        /// a valid scene that is no preview scene throws (measured: tests/projects/scenesave
        /// scene-api-rest preview.close*, contents.close).</summary>
        public static bool ClosePreviewScene(Scene scene)
        {
            var data = scene.Data;
            if (data == null) return false;
            if (!data.IsPreview) throw new ArgumentException("EditorSceneManager.ClosePreviewScene failed; a non preview scene was passed in");
            PrefabContents.SceneClosing(data);
            foreach (var root in data.Roots.ToArray())
                if (root != null) Object.DestroyImmediate(root);
            SceneRegistry.Forget(data);
            return true;
        }

        [Unbound.EditorFaithful("scenes only reload from Edit mode (after an asset change), never while playing")]
        public static bool IsReloading(Scene scene) => false;

        /// <summary>The scene culling mask of a scene: the default mask for main-stage scenes,
        /// a per-scene allocated bit (0..59) for preview scenes, and 0 for an invalid scene
        /// (measured: tests/projects/scenesave cull.mask, sceneprefabrest stage.open.isoExtra).</summary>
        public static ulong GetSceneCullingMask(Scene scene) => scene.Data is SceneData d ? d.CullingMask : 0UL;

        /// <summary>Unbound's Editor opens preview scenes only for prefab contents loaded by script
        /// (PrefabUtility.LoadPrefabContents, measured: tests/projects/scenesave prefab-writes
        /// contentsCopy.preview); no scene opened as a document is one, and a prefab asset's object
        /// is in none (measured: tests/projects/scenesave preview.*).</summary>
        public static bool IsPreviewScene(Scene scene) => scene.Data?.IsPreview == true;

        public static bool IsPreviewSceneObject(Object obj) =>
            (obj as GameObject ?? (obj as Component)?.gameObject) is GameObject go && go.scene.Data?.IsPreview == true;

        public static Scene NewScene(NewSceneSetup setup) => NewScene(setup, NewSceneMode.Single);

        public static Scene NewScene(NewSceneSetup setup, [DefaultValue("NewSceneMode.Single")] NewSceneMode mode)
        {
            // A scene is not added beside an untitled one, saved or not (matches the Unity
            // 6000.0.71f1 Editor, tests/projects/vfxwrites scene new additive: a clean untitled scene).
            if (mode == NewSceneMode.Additive && SceneRegistry.Loaded.Any(s => s.IsLoaded && string.IsNullOrEmpty(s.Path)))
                throw new InvalidOperationException("Cannot create a new scene additively with an untitled scene unsaved.");
            if (mode == NewSceneMode.Single)
                foreach (var data in SceneRegistry.Loaded.ToArray())
                    sceneClosing?.Invoke(new Scene(data.Handle), true);
            var scene = SceneManagerInternal.NewEmpty(mode == NewSceneMode.Additive);
            if (setup == NewSceneSetup.DefaultGameObjects)
            {
                var previous = SceneRegistry.Active;
                AddDefaultGameObjects(scene.Data);
                if (mode == NewSceneMode.Additive && previous != null) SceneRegistry.Active = previous;
            }
            newSceneCreated?.Invoke(scene, setup, mode);
            return scene;
        }

        /// <summary>The new scene's objects, as the Editor's (tests/projects/scenesave Fresh.unity): a
        /// camera drawn first and a warm directional light with soft shadows. The scene is left
        /// active.</summary>
        static void AddDefaultGameObjects(SceneData scene)
        {
            SceneRegistry.Active = scene;
            var camera = new GameObject("Main Camera", typeof(Camera), typeof(AudioListener)) { tag = "MainCamera" };
            camera.transform.position = new Vector3(0f, 1f, -10f);
            camera.GetComponent<Camera>().depth = -1f;
            var light = new GameObject("Directional Light", typeof(Light));
            var angles = new Vector3(50f, -30f, 0f);
            light.transform.SetPositionAndRotation(new Vector3(0f, 3f, 0f), Quaternion.Euler(angles));
            light.transform.SetLocalEulerHint(angles);
            var l = light.GetComponent<Light>();
            l.type = LightType.Directional;
            l.color = new Color(1f, 0.95686275f, 0.8392157f, 1f);
            l.shadows = LightShadows.Soft;
        }

        /// <summary>Writes a new scene file at <paramref name="scenePath"/> (with the new scene's
        /// camera and light when asked, and no skybox) without opening it, also in Play mode; false
        /// when it cannot be written there. Whether it raises the scene callbacks is not measured
        /// (none is).</summary>
        internal static bool CreateSceneAsset(string scenePath, bool createDefaultGameObjects)
        {
            var path = SceneFiles.ProjectRelative(scenePath);
            AssetModificationProcessorInternal.OnWillCreateAsset(path);
            using var write = SessionImports.Write();
            var previous = SceneRegistry.Active;
            var scene = NewPreviewScene();
            scene.Data.IsNewSceneAsset = true;
            try
            {
                if (createDefaultGameObjects) AddDefaultGameObjects(scene.Data);
                SceneRegistry.Active = previous;
                return SceneFiles.Save(scene.Data, path);
            }
            finally
            {
                SceneRegistry.Active = previous;
                ClosePreviewScene(scene);
            }
        }

        public static Scene OpenScene(string scenePath) => OpenScene(scenePath, OpenSceneMode.Single);

        public static Scene OpenScene(string scenePath, [DefaultValue("OpenSceneMode.Single")] OpenSceneMode mode)
        {
            if (string.IsNullOrEmpty(scenePath)) throw new ArgumentException("Scene path cannot be null or empty.", nameof(scenePath));
            if (UnityEngine.Application.isPlaying)
                throw new InvalidOperationException("This cannot be used during play mode, please use SceneManager.LoadScene()/SceneManager.LoadSceneAsync() instead.");
            if (mode == OpenSceneMode.AdditiveWithoutLoading && !SceneManagerInternal.SceneAssetExists(scenePath))
                throw new ArgumentException($"Cannot open scene with path \"{scenePath}\".");
            sceneOpening?.Invoke(scenePath, mode);
            // The scenes a Single open replaces are closing, then closed as they go.
            if (mode == OpenSceneMode.Single)
                foreach (var data in SceneRegistry.Loaded.ToArray())
                    sceneClosing?.Invoke(new Scene(data.Handle), true);
            var scene = mode == OpenSceneMode.AdditiveWithoutLoading
                ? SceneManagerInternal.OpenPathWithoutLoading(scenePath)
                : SceneManagerInternal.OpenPath(scenePath, mode != OpenSceneMode.Single);
            sceneOpened?.Invoke(scene, mode);
            return scene;
        }

        /// <summary>
        /// Reloads a saved scene from its file, its changes discarded (the Test Framework reloads
        /// the saved scenes a test left dirty). Measured for the only loaded scene
        /// (tests/projects/scenesave prefab-writes reload*): it opens again as OpenScene opens a
        /// scene alone (sceneOpening, sceneClosing, sceneClosed, sceneOpened), dirty or not; the
        /// Scene passed in is no longer valid; one ChangeScene change of the new scene is published;
        /// the undo history is gone; an untitled scene throws; an invalid one answers false. Another
        /// scene among several reloads in its place, the active one staying active (unmeasured).
        /// </summary>
        internal static bool ReloadScene(Scene scene)
        {
            var data = scene.Data;
            if (data == null) return false;
            if (string.IsNullOrEmpty(data.Path))
                throw new ArgumentException("ReloadScene cannot be used with a scene that haven't been saved yet: " + data.Name);
            if (UnityEngine.Application.isPlaying) throw new InvalidOperationException(PlayModeRefusal);
            var loaded = SceneRegistry.Loaded;
            int index = loaded.IndexOf(data);
            bool alone = loaded.Count(s => s.IsLoaded) <= 1;
            bool active = SceneRegistry.Active == data;
            Undo.ClearAll();
            Scene reloaded;
            if (alone) reloaded = OpenScene(data.Path, OpenSceneMode.Single);
            else
            {
                CloseScene(scene, true);
                reloaded = OpenScene(data.Path, OpenSceneMode.Additive);
                var opened = reloaded.Data;
                if (opened != null && index >= 0 && loaded.Remove(opened)) loaded.Insert(Math.Min(index, loaded.Count), opened);
                if (active && opened != null) SceneRegistry.Active = opened;
            }
            ObjectChangeEvents.Note(ObjectChangeKind.ChangeScene, new ChangeSceneEventArgs(reloaded));
            return true;
        }

        internal static void Internal_SceneClosed(Scene scene) => sceneClosed?.Invoke(scene);

        public static bool CloseScene(Scene scene, bool removeScene)
        {
            var data = scene.Data;
            if (data == null) return false;
            sceneClosing?.Invoke(scene, removeScene);
            var closed = SceneManagerInternal.Close(data, removeScene);
            if (closed) sceneClosed?.Invoke(scene);
            return closed;
        }

        public static bool SaveScene(Scene scene) => SaveScene(scene, "", false);

        public static bool SaveScene(Scene scene, string dstScenePath) => SaveScene(scene, dstScenePath, false);

        public static bool SaveScene(Scene scene, [DefaultValue("\"\"")] string dstScenePath, [DefaultValue("false")] bool saveAsCopy)
        {
            if (UnityEngine.Application.isPlaying) throw new InvalidOperationException(PlayModeRefusal);
            Undo.FlushDirtiness();
            if (scene.Data == null) return false;
            using var write = SessionImports.Write();
            return Save(new[] { (scene, dstScenePath) }, saveAsCopy);
        }

        const string PlayModeRefusal = "This cannot be used during play mode.";

        /// <summary>Saves the dirty ones of the scenes.</summary>
        public static bool SaveScenes(Scene[] scenes)
        {
            using var write = SessionImports.Write();
            if (scenes == null) throw new ArgumentNullException(nameof(scenes));
            if (UnityEngine.Application.isPlaying) throw new InvalidOperationException(PlayModeRefusal);
            Undo.FlushDirtiness();
            var dirty = new List<(Scene, string)>();
            // A scene given twice is saved once (as by the one-at-a-time saves before).
            var seen = new HashSet<SceneData>(ReferenceEqualityComparer.Instance);
            foreach (var s in scenes)
                if (s.Data is SceneData data && data.IsDirty && seen.Add(data)) dirty.Add((s, ""));
            return dirty.Count == 0 || Save(dirty, false);
        }

        /// <summary>One save of scenes (SaveScene: one; SaveScenes: the dirty ones), each to its
        /// destination or its own path. The processors' OnWillSaveAssets get, in one call, the
        /// paths of the scenes saved to their own path, and a scene among them is written only when
        /// they return its path (else not saved, still dirty, false); an untitled scene's first save
        /// hands them nothing and is written. Then sceneSaving for each scene, the files, and
        /// sceneSaved for each (matches the Unity 6000.0.71f1 Editor, tests/projects/vfxwrites
        /// scene save new|edited|open|dropped|two open: one call for two scenes, their order in it
        /// differing from run to run; a titled scene saved to another path is unmeasured: as the
        /// untitled one here).</summary>
        static bool Save(IReadOnlyList<(Scene Scene, string Destination)> scenes, bool saveAsCopy)
        {
            bool all = true;
            var planned = new List<(Scene Scene, SceneData Data, string Path, bool Own)>();
            foreach (var (scene, destination) in scenes)
            {
                var data = scene.Data;
                var path = string.IsNullOrEmpty(destination) ? data.Path : destination;
                if (string.IsNullOrEmpty(path))
                {
                    // An untitled scene saved without a path asks where with the save panel, cancelled
                    // as the batch-mode Editor cancels it (matches the Unity 6000.0.71f1 Editor,
                    // tests/projects/scenesave build-scenes untitled.*, SaveScenes and SaveOpenScenes too).
                    EditorUtility.Cancelled("FileDialog", "Save Scene ");
                    all = false;
                    continue;
                }
                if (!SceneFiles.CanSave(data, path)) { all = false; continue; }
                path = SceneFiles.ProjectRelative(path);
                bool own = !string.IsNullOrEmpty(data.Path) && string.Equals(SceneFiles.ProjectRelative(data.Path), path, StringComparison.Ordinal);
                planned.Add((scene, data, path, own));
            }
            if (planned.Count == 0) return false;
            var offered = planned.Where(p => p.Own).Select(p => p.Path).ToArray();
            var returned = AssetModificationProcessorInternal.OnWillSaveAssets(offered);
            var saving = new List<(Scene Scene, SceneData Data, string Path)>();
            foreach (var p in planned)
            {
                if (p.Own && Array.IndexOf(returned, p.Path) < 0) { all = false; continue; }
                saving.Add((p.Scene, p.Data, p.Path));
            }
            foreach (var p in saving) sceneSaving?.Invoke(p.Scene, p.Path);
            var saved = new List<Scene>();
            foreach (var p in saving)
            {
                if (!SceneFiles.Save(p.Data, p.Path)) { all = false; continue; }
                EditorSession.InvalidatePlayModeRamCache();
                if (!saveAsCopy)
                {
                    PruneDestroyedFileIds(p.Data);
                    p.Data.Path = p.Path;
                    p.Data.Name = System.IO.Path.GetFileNameWithoutExtension(p.Path);
                    p.Data.IsDirty = false;
                    if (!EditorSession.IsPlaying && !EditorSession.InteractiveEditMode && Compat.SceneFileInstanceIdsMeasured)
                    {
                        RenderSettings.MarkSaved(p.Data);
                        p.Data.EditModeSnapshot = Unbound.Editor.EditorSession.SnapshotAfterSave(p.Data, p.Data.EditModeSnapshot as Unbound.Editor.EditorSession.EditModeSnapshot);
                    }
                    else
                    {
                        if (!EditorSession.IsPlaying && Compat.SceneFileInstanceIdsMeasured)
                            RenderSettings.MarkSaved(p.Data);
                        p.Data.EditModeSnapshot = null;
                    }
                }
                saved.Add(p.Scene);
            }
            foreach (var scene in saved) sceneSaved?.Invoke(scene);
            return all;
        }

        /// <summary>Removes destroyed non-missing objects from <see cref="SceneData.FileIds"/> once
        /// a non-copy save has written the scene without them, so subsequent clean-reload checks do
        /// not treat already-saved deletions as unsaved edits.</summary>
        static void PruneDestroyedFileIds(SceneData data)
        {
            List<Object> dead = null;
            foreach (var pair in data.FileIds)
                if (pair.Key is null || (pair.Key.m_Destroyed && !MissingScripts.IsMissing(pair.Key)))
                    (dead ??= new List<Object>()).Add(pair.Key);
            if (dead != null)
                foreach (var obj in dead) data.FileIds.Remove(obj);
        }

        public static bool SaveOpenScenes() => SaveScenes(SceneRegistry.Loaded.Where(s => s.IsLoaded).Select(s => new Scene(s.Handle)).ToArray());

        public static bool SaveCurrentModifiedScenesIfUserWantsTo()
        {
            if (Compat.EditorAppSelectionHelpersMeasured && UnityEngine.Application.isPlaying)
                throw new InvalidOperationException(PlayModeRefusal);
            return SaveModifiedScenesIfUserWantsTo(SceneRegistry.Loaded.Select(s => new Scene(s.Handle)).ToArray());
        }

        /// <summary>With modified scenes, the dialog asking to save them is cancelled as the
        /// batch-mode Editor cancels it (its assertion measured in tests/projects/scenesave for one
        /// scene; each scene's name is one line of the message): nothing is saved and the answer is
        /// false, to stop what asked.</summary>
        public static bool SaveModifiedScenesIfUserWantsTo(Scene[] scenes)
        {
            if (scenes == null) throw new ArgumentNullException(nameof(scenes));
            if (Compat.EditorAppSelectionHelpersMeasured && UnityEngine.Application.isPlaying)
                throw new InvalidOperationException(PlayModeRefusal);
            Undo.FlushDirtiness();
            var modified = new List<string>();
            foreach (var s in scenes)
                if (s.Data is SceneData data && data.IsDirty) modified.Add(data.Name.Length > 0 ? data.Name : "Untitled");
            if (modified.Count == 0) return true;
            var names = string.Concat(modified.Select(n => "\n " + n));
            // The scene dialog's own title and text, cancelled as every dialog nobody can answer.
            EditorUtility.Cancelled("DisplayDialog", $"Scene(s) Have Been Modified Do you want to save the changes you made in the scenes:{names}\n\nYour changes will be lost if you don't save them.");
            return false;
        }

        /// <summary>A change to one of the scene's objects (EditorUtility.SetDirty): the scene is
        /// dirty, sceneDirtied raised when it was not.</summary>
        internal static void Dirty(SceneData data)
        {
            if (!data.IsLoaded) return;
            data.DirtyID++;
            if (!UnityEngine.Application.isPlaying) EditorSession.QueuePlayerLoopUpdate();
            if (data.IsDirty) return;
            data.IsDirty = true;
            sceneDirtied?.Invoke(new Scene(data.Handle));
        }

        public static bool MarkSceneDirty(Scene scene)
        {
            if (UnityEngine.Application.isPlaying) throw new InvalidOperationException(PlayModeRefusal);
            var data = scene.Data;
            if (data == null || !data.IsLoaded) return false;
            data.DirtyID++;
            data.IsDirty = true;
            EditorSession.QueuePlayerLoopUpdate();
            sceneDirtied?.Invoke(scene);
            // A change of the scene (measured: tests/projects/scenesave prefab-writes reload.event,
            // published after the scene was reloaded, so for a scene no longer valid).
            ObjectChangeEvents.Note(ObjectChangeKind.ChangeScene, new ChangeSceneEventArgs(scene));
            return true;
        }

        public static void MarkAllScenesDirty()
        {
            foreach (var data in SceneRegistry.Loaded)
                if (data.IsLoaded) MarkSceneDirty(new Scene(data.Handle));
        }

        public static SceneSetup[] GetSceneManagerSetup() =>
            SceneRegistry.Loaded.Select(s => new SceneSetup
            {
                path = s.Path,
                isLoaded = s.IsLoaded,
                isActive = s == SceneRegistry.Active,
            }).ToArray();

        /// <summary>Opens the scenes a setup lists (untitled ones come back empty).</summary>
        public static void RestoreSceneManagerSetup(SceneSetup[] value)
        {
            OpenSceneSetup(value);
            sceneManagerSetupRestored?.Invoke(SceneRegistry.Loaded.Select(s => new Scene(s.Handle)).ToArray());
        }

        internal readonly struct PreparedSceneSetup
        {
            internal readonly SceneSetup Setup;
            internal readonly List<YDocument> Documents;
            internal readonly bool HasDocuments;
            internal readonly DateTime FileTimestampUtc;
            internal readonly long FileLength;

            internal PreparedSceneSetup(SceneSetup setup, List<YDocument> documents, bool hasDocuments,
                DateTime fileTimestampUtc = default, long fileLength = -1)
            {
                Setup = setup;
                Documents = documents;
                HasDocuments = hasDocuments;
                FileTimestampUtc = fileTimestampUtc;
                FileLength = fileLength;
            }
        }

        internal static bool TryPrepareSceneSetup(SceneSetup[] setup, out PreparedSceneSetup[] prepared, out string problem,
            Dictionary<string, PreparedSceneSetup> reuse = null, bool allowMissingReuse = false)
        {
            if (setup == null || setup.Length == 0)
            {
                prepared = Array.Empty<PreparedSceneSetup>();
                problem = null;
                return true;
            }
            var staged = new PreparedSceneSetup[setup.Length];
            for (int i = 0; i < setup.Length; i++)
            {
                var item = setup[i];
                if (!item.isLoaded && !string.IsNullOrEmpty(item.path))
                {
                    prepared = null;
                    problem = $"Load or close '{item.path}' to use virtual-player scene restoration.";
                    return false;
                }
                if (string.IsNullOrEmpty(item.path))
                {
                    staged[i] = new PreparedSceneSetup(item, null, false);
                    continue;
                }
                var fullPath = System.IO.Path.Combine(UnityEngine.ProjectInfo.ProjectPath, item.path);
                bool exists = System.IO.File.Exists(fullPath);
                DateTime writeTime = default;
                long fileLength = -1;
                if (exists)
                {
                    try
                    {
                        var info = new System.IO.FileInfo(fullPath);
                        writeTime = info.LastWriteTimeUtc;
                        fileLength = info.Length;
                    }
                    catch (System.IO.IOException) { exists = false; }
                    catch (UnauthorizedAccessException) { exists = false; }
                }
                if (reuse != null && reuse.TryGetValue(item.path, out var reused) && reused.HasDocuments
                    && ((allowMissingReuse && !exists) || (exists && writeTime == reused.FileTimestampUtc && fileLength == reused.FileLength)))
                {
                    staged[i] = new PreparedSceneSetup(item, reused.Documents, true, reused.FileTimestampUtc, reused.FileLength);
                    continue;
                }
                if (!exists)
                {
                    prepared = null;
                    problem = $"Virtual-player scene restoration requires the saved scene '{item.path}'.";
                    return false;
                }
                if (!SceneLoader.TryReadDocuments(item.path, out var docs, out var readError))
                {
                    prepared = null;
                    problem = $"Virtual-player scene restoration could not read '{item.path}': {readError ?? "unknown error"}";
                    return false;
                }
                staged[i] = new PreparedSceneSetup(item, docs, true, writeTime, fileLength);
            }
            prepared = staged;
            problem = null;
            return true;
        }

        internal static void OpenPreparedSceneSetup(PreparedSceneSetup[] value, bool playModeEntry = false, SceneData firstPrepared = null)
        {
            if (value == null || value.Length == 0) throw new ArgumentException("Scene Manager Setup cannot be empty.", nameof(value));
            Scene active = default;
            bool first = true;
            bool pendingSingleNote = false;
            foreach (var entry in value)
            {
                var setup = entry.Setup;
                Scene scene;
                if (!string.IsNullOrEmpty(setup.path) && (entry.HasDocuments || playModeEntry ||
                    SceneManagerInternal.SceneAssetExists(setup.path)))
                {
                    // Measured (Unity 6000.0.71f1, tests/projects/mppmclones editor-lifecycle-controls.txt):
                    // first Play-entry scene runs startup initializers and reports PlayModeEntry (4);
                    // additional startup scenes report LoadSceneMode.Additive (1) without re-running them.
                    if (playModeEntry)
                    {
                        scene = SceneManagerInternal.LoadPath(setup.path, playModeEntry: true,
                            prepared: first ? firstPrepared : null, additive: !first,
                            documents: entry.Documents, hasDocuments: entry.HasDocuments,
                            reportedMode: first ? SceneManagerInternal.PlayModeEntry : LoadSceneMode.Additive,
                            playModeInitializers: first);
                    }
                    else if (!setup.isLoaded)
                    {
                        if (first)
                        {
                            SceneManagerInternal.ClearLoadedForSetup();
                            pendingSingleNote = true;
                        }
                        scene = SceneManagerInternal.OpenPathWithoutLoading(setup.path);
                    }
                    else
                    {
                        scene = SceneManagerInternal.OpenPath(setup.path, !first,
                            documents: entry.Documents, hasDocuments: entry.HasDocuments);
                        if (pendingSingleNote && scene.isLoaded)
                        {
                            EditorSession.NoteSingleSceneOpened();
                            pendingSingleNote = false;
                        }
                    }
                }
                else
                {
                    if (playModeEntry)
                    {
                        SceneData untitled;
                        if (first && firstPrepared != null && SceneRegistry.Get(firstPrepared.Handle) == firstPrepared)
                        {
                            untitled = firstPrepared;
                            foreach (var root in untitled.Roots.ToArray())
                                if (root != null && SceneManagerInternal.KeptBySingleLoad(root))
                                    SceneRegistry.MoveToScene(root, SceneRegistry.Detached);
                            if (!SceneRegistry.Loaded.Contains(untitled)) SceneRegistry.Loaded.Add(untitled);
                            untitled.IsLoaded = true;
                            untitled.LoadingState = Scene.LoadingState.Loaded;
                            SceneRegistry.Active = untitled;
                            scene = new Scene(untitled.Handle);
                        }
                        else scene = SceneManagerInternal.NewEmpty(!first);
                        if (first) Unbound.Runtime.RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad);
                        EditorInitialization.ProcessScene(scene);
                        if (first)
                        {
                            Time.LevelLoaded();
                            SceneManager.Internal_ActiveSceneChanged(default, scene);
                        }
                        SceneManager.Internal_SceneLoaded(scene, first ? SceneManagerInternal.PlayModeEntry : LoadSceneMode.Additive);
                    }
                    else scene = SceneManagerInternal.NewEmpty(!first);
                }
                first = false;
                if (setup.isActive) active = scene;
            }
            if (active.IsValid()) SetActiveScene(active);
        }

        internal static void OpenSceneSetup(SceneSetup[] value, bool playModeEntry = false)
        {
            if (value == null || value.Length == 0) throw new ArgumentException("Scene Manager Setup cannot be empty.", nameof(value));
            var entries = new PreparedSceneSetup[value.Length];
            for (int i = 0; i < value.Length; i++) entries[i] = new PreparedSceneSetup(value[i], null, false);
            OpenPreparedSceneSetup(entries, playModeEntry);
        }

        public static bool DetectCrossSceneReferences(Scene scene)
        {
            Stubs.Ignored("EditorSceneManager.DetectCrossSceneReferences", "does not look for cross-scene references");
            return false;
        }

        public static Scene LoadSceneInPlayMode(string path, LoadSceneParameters parameters)
        {
            if (!UnityEngine.Application.isPlaying) throw new InvalidOperationException("This can only be used during play mode, please use EditorSceneManager.OpenScene() instead.");
            return SceneManagerInternal.OpenPath(path, parameters.loadSceneMode == LoadSceneMode.Additive, opened: false);
        }

        public static AsyncOperation LoadSceneAsyncInPlayMode(string path, LoadSceneParameters parameters)
        {
            if (!UnityEngine.Application.isPlaying) throw new InvalidOperationException("This can only be used during play mode, please use EditorSceneManager.OpenScene() instead.");
            return SceneManagerInternal.LoadPathAsync(path, parameters).Operation;
        }
    }

    [Serializable]
    public partial class SceneSetup
    {
        [SerializeField] string m_Path;
        [SerializeField] bool m_IsLoaded;
        [SerializeField] bool m_IsActive;
        [SerializeField] bool m_IsSubScene;

        public string path { get => m_Path; set => m_Path = value; }
        public bool isLoaded { get => m_IsLoaded; set => m_IsLoaded = value; }
        public bool isActive { get => m_IsActive; set => m_IsActive = value; }
        public bool isSubScene { get => m_IsSubScene; set => m_IsSubScene = value; }
    }

    public enum NewSceneSetup
    {
        EmptyScene,
        DefaultGameObjects,
    }

    public enum NewSceneMode
    {
        Single,
        Additive,
    }

    public enum OpenSceneMode
    {
        Single,
        Additive,
        AdditiveWithoutLoading,
    }
}

namespace UnityEditor
{
    /// <summary>A scene file as an asset.</summary>
    public partial class SceneAsset : UnityEngine.Object
    {
        internal SceneAsset() { }
    }
}

namespace UnityEditor.SceneManagement
{
    [Flags]
    internal enum PreviewSceneFlags
    {
        NoFlags = 0,
        IsPreviewScene = 1,
        AllowCamerasForRendering = 2,
        AllowMonoBehaviourEvents = 4,
        AllowGlobalIlluminationLights = 8,
        AllowAutoPlayAudioSources = 16,
        AllFlags = 31,
    }
}
