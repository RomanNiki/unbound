using System;
using System.Collections.Generic;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    [Serializable]
    public enum DataMode
    {
        Disabled = 0,
        Authoring = 1,
        Mixed = 2,
        Runtime = 3,
    }

    /// <summary>
    /// The Editor's selection. Nothing is selected when Play mode starts; editor code may select
    /// objects, and <see cref="selectionChanged"/> fires on the Editor's next update, as the native
    /// selection notifies.
    /// </summary>
    public sealed partial class Selection
    {
        static readonly int[] s_SingleSelectionCache = new int[1];
        static int[] s_Ids = Array.Empty<int>();
        static readonly HashSet<int> s_SelectedIds = new HashSet<int>();
        static int s_Active;
        static int s_Context;
        static DataMode s_DataModeHint = DataMode.Disabled;
        static bool s_Changed;
        static bool s_PostProcessMetadataPending;
        static Action<int> s_SelectedObjectWasDestroyed;
        static Action<int> s_NonSelectedObjectWasDestroyed;
        static Action s_PostProcessSelectionMetadata;

        internal static void EvictDomainObjects(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            // Use ObjectRegistry.FindById (never Find/FindOrReloadById) so evicted domain assets
            // are not reloaded from disk back into the outgoing collectible AssemblyLoadContext.
            bool clear = false;
            foreach (var id in s_Ids)
            {
                var o = ObjectRegistry.FindById(id);
                if (o != null && GameDomain.BelongsTo(o.GetType(), oldContext)) { clear = true; break; }
            }
            if (!clear && s_Active != 0 && ObjectRegistry.FindById(s_Active) is { } a && GameDomain.BelongsTo(a.GetType(), oldContext)) clear = true;
            if (!clear && s_Context != 0 && ObjectRegistry.FindById(s_Context) is { } c && GameDomain.BelongsTo(c.GetType(), oldContext)) clear = true;
            if (clear)
            {
                s_Ids = Array.Empty<int>();
                s_SelectedIds.Clear();
                s_Active = 0;
                s_Context = 0;
                s_DataModeHint = DataMode.Disabled;
                s_Changed = false;
                s_PostProcessMetadataPending = false;
            }
        }

        public static Action selectionChanged;

        internal static event Action<int> selectedObjectWasDestroyed
        {
            add
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Selection.selectedObjectWasDestroyed");
                    return;
                }
                s_SelectedObjectWasDestroyed += value;
            }
            remove
            {
                if (!Compat.EditorAppSelectionHelpersMeasured) return;
                s_SelectedObjectWasDestroyed -= value;
            }
        }

        internal static event Action<int> nonSelectedObjectWasDestroyed
        {
            add
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Selection.nonSelectedObjectWasDestroyed");
                    return;
                }
                s_NonSelectedObjectWasDestroyed += value;
            }
            remove
            {
                if (!Compat.EditorAppSelectionHelpersMeasured) return;
                s_NonSelectedObjectWasDestroyed -= value;
            }
        }

        internal static event Action postProcessSelectionMetadata
        {
            add
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Selection.postProcessSelectionMetadata");
                    return;
                }
                s_PostProcessSelectionMetadata += value;
            }
            remove
            {
                if (!Compat.EditorAppSelectionHelpersMeasured) return;
                s_PostProcessSelectionMetadata -= value;
            }
        }

        static void Internal_SelectedObjectWasDestroyed(int instanceID) => s_SelectedObjectWasDestroyed?.Invoke(instanceID);

        static void Internal_NonSelectedObjectWasDestroyed(int instanceID) => s_NonSelectedObjectWasDestroyed?.Invoke(instanceID);

        static void Internal_PostProcessSelectionMetadata() => s_PostProcessSelectionMetadata?.Invoke();

        static Selection()
        {
            EditorApplication.InternalUpdate += NotifyIfChanged;
            Object.EngineObjectUnloadedOrDestroyed += OnObjectUnavailable;
        }

        static void NotifyIfChanged()
        {
            if (s_PostProcessMetadataPending)
            {
                s_PostProcessMetadataPending = false;
                try { Internal_PostProcessSelectionMetadata(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            if (!s_Changed) return;
            s_Changed = false;
            selectionChanged?.Invoke();
        }

        // Keep removals constant-time during destruction. Rebuild the ordered view once when
        // a reader or the next selection edit needs it.
        static int[] CurrentIds()
        {
            if (s_Ids.Length != s_SelectedIds.Count)
                s_Ids = s_Ids.Where(s_SelectedIds.Contains).ToArray();
            return s_Ids;
        }

        internal static ReadOnlySpan<int> CurrentIdsSpan => CurrentIds();

        static void SetSelection(int[] ids, int active, int context, DataMode dataModeHint = DataMode.Disabled,
            bool allowComponentActive = false, bool schedulePostMeta = true, bool recordUndo = true)
        {
            var measured = Compat.SelectionMutationsMeasured;
            var helpersMeasured = Compat.EditorAppSelectionHelpersMeasured;
            var clean = (measured ? ids : ids.Where(id => id != 0)).Distinct().ToArray();
            if (!allowComponentActive)
            {
                if (clean.Length == 0)
                    active = 0;
                else if ((!measured || helpersMeasured) && (active == 0 || Array.IndexOf(clean, active) < 0))
                    active = clean[0];
            }
            // The active asset is resolved on assignment. Other IDs can stay unloaded.
            if (measured) _ = Find(active);
            var effectiveDm = helpersMeasured ? dataModeHint : DataMode.Disabled;
            var previous = CurrentIds();
            if (s_Active == active && s_Context == context && s_DataModeHint == effectiveDm && previous.SequenceEqual(clean)) return;
            if (recordUndo && !Undo.isProcessing)
                Undo.RecordSelection(previous, s_Active, s_Context, s_DataModeHint, clean, active, context, effectiveDm);
            s_Ids = clean;
            s_SelectedIds.Clear();
            s_SelectedIds.UnionWith(clean);
            s_Active = active;
            s_Context = context;
            s_DataModeHint = effectiveDm;
            s_Changed = true;
            Tools.InvalidateHandlePosition();
            if (helpersMeasured && schedulePostMeta) s_PostProcessMetadataPending = true;
        }

        static void OnObjectUnavailable(int instanceID, bool destroyed)
        {
            var wasActive = s_Active == instanceID;
            var wasSelected = s_SelectedIds.Contains(instanceID);
            var helpersMeasured = Compat.EditorAppSelectionHelpersMeasured;
            var lostContext = !helpersMeasured && destroyed && s_Context == instanceID;
            if (Compat.SelectionMutationsMeasured && (wasActive || lostContext || wasSelected))
            {
                if (wasSelected) s_SelectedIds.Remove(instanceID);
                if (wasActive) s_Active = 0;
                if (lostContext) s_Context = 0;
                if (wasActive || wasSelected)
                {
                    s_Changed = true;
                    Tools.InvalidateHandlePosition();
                }
            }
            if (helpersMeasured)
            {
                if (wasSelected || wasActive)
                {
                    if (s_SelectedObjectWasDestroyed != null) Internal_SelectedObjectWasDestroyed(instanceID);
                }
                else if (s_NonSelectedObjectWasDestroyed != null)
                {
                    Internal_NonSelectedObjectWasDestroyed(instanceID);
                }
            }
        }

        static void SetActiveSelection(int id, int context, DataMode dataModeHint = DataMode.Disabled)
        {
            var selectedId = id;
            if (Compat.SelectionMutationsMeasured && Find(id) is Component component && component.gameObject != null)
                selectedId = component.gameObject.GetInstanceID();
            SetSelection(id == 0 ? Array.Empty<int>() : new[] { selectedId }, id, context, dataModeHint, allowComponentActive: true);
        }

        /// <summary>Undo and redo put a recorded selection back.</summary>
        internal static void Restore(int[] ids, int active, int context = 0, DataMode dataModeHint = DataMode.Disabled)
        {
            bool helpersMeasured = Compat.EditorAppSelectionHelpersMeasured;
            SetSelection(ids, active, helpersMeasured ? context : 0, helpersMeasured ? dataModeHint : DataMode.Disabled,
                allowComponentActive: true, schedulePostMeta: false, recordUndo: false);
            if (helpersMeasured)
            {
                s_PostProcessMetadataPending = false;
                Internal_PostProcessSelectionMetadata();
            }
        }

        static Object Find(int id)
        {
            if (id == 0) return null;
            return Compat.SelectionMutationsMeasured ? AssetDatabaseRuntime.FindOrReloadById(id) : ObjectRegistry.FindById(id);
        }

        static IEnumerable<Object> Selected() => CurrentIds().Select(Find).Where(o => o != null);

        public static Object activeObject
        {
            get => Find(s_Active);
            set
            {
                if (Compat.SelectionMutationsMeasured) activeInstanceID = value != null ? value.GetInstanceID() : 0;
                else SetActiveObjectWithContext(value, null);
            }
        }

        public static GameObject activeGameObject
        {
            get => activeObject switch
            {
                GameObject go => go,
                Component c => c.gameObject,
                _ => null,
            };
            set => activeObject = value;
        }

        public static Transform activeTransform
        {
            get
            {
                var go = Compat.SelectionMutationsMeasured ? activeGameObject : activeObject as GameObject;
                return go != null && !go.IsPersistentAsset ? go.transform : null;
            }
            set => activeObject = Compat.SelectionMutationsMeasured ? value : value != null ? value.gameObject : null;
        }

        public static Object activeContext => Find(s_Context);

        internal static int activeContextInstanceID
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Selection.activeContextInstanceID");
                    return default;
                }
                return s_Context;
            }
        }

        internal static DataMode dataModeHint
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Selection.dataModeHint");
                    return default;
                }
                return s_DataModeHint;
            }
        }

        public static int activeInstanceID
        {
            get => Compat.SelectionMutationsMeasured || Find(s_Active) != null ? s_Active : 0;
            set
            {
                if (Compat.SelectionMutationsMeasured && value == s_Active)
                {
                    if (Compat.EditorAppSelectionHelpersMeasured)
                    {
                        if (s_Context == 0 && s_DataModeHint == DataMode.Disabled) return;
                        SetActiveSelection(value, 0, DataMode.Disabled);
                        return;
                    }
                    if (s_Context != 0) SetSelection(CurrentIds(), value, 0);
                    return;
                }
                SetActiveSelection(value, 0, DataMode.Disabled);
            }
        }

        public static Object[] objects
        {
            get => Selected().ToArray();
            set
            {
                var ids = ExtractObjectIds(value);
                SetSelection(ids, ids.Length > 0 ? ids[0] : 0, Compat.SelectionMutationsMeasured ? 0 : s_Context, DataMode.Disabled);
            }
        }

        static int[] ExtractObjectIds(Object[] items) =>
            (items ?? Array.Empty<Object>()).Where(o => o != null).Select(o => o.GetInstanceID()).ToArray();

        public static int[] instanceIDs
        {
            get => Compat.SelectionMutationsMeasured ? (int[])CurrentIds().Clone()
                : Selected().Select(o => o.GetInstanceID()).ToArray();
            set
            {
                var measured = Compat.SelectionMutationsMeasured;
                if (measured && value == null) throw new ArgumentNullException(nameof(instanceIDs));
                var ids = value ?? Array.Empty<int>();
                SetSelection(ids, ids.Length > 0 ? ids[0] : 0, measured ? 0 : s_Context, DataMode.Disabled);
            }
        }

        internal static void SetSelectionWithActiveObject(Object[] newSelection, Object activeObject)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.SetSelectionWithActiveObject");
                return;
            }
            var ids = ExtractObjectIds(newSelection);
            int activeId = activeObject != null ? activeObject.GetInstanceID() : 0;
            SetSelection(ids, activeId, 0, DataMode.Disabled);
        }

        internal static void SetSelectionWithActiveInstanceID(int[] newSelection, int activeObject)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.SetSelectionWithActiveInstanceID");
                return;
            }
            if (newSelection == null) throw new ArgumentNullException(nameof(newSelection));
            SetSelection(newSelection, activeObject, 0, DataMode.Disabled);
        }

        internal static void SetFullSelection(Object[] newSelection, Object activeObject, Object context, DataMode dataModeHint)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.SetFullSelection");
                return;
            }
            var ids = ExtractObjectIds(newSelection);
            int activeId = activeObject != null ? activeObject.GetInstanceID() : 0;
            int contextId = context != null ? context.GetInstanceID() : 0;
            SetSelection(ids, activeId, contextId, dataModeHint);
        }

        internal static void SetFullSelectionByID(int[] newSelection, int activeObjectInstanceID, int contextInstanceID, DataMode dataModeHint)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.SetFullSelectionByID");
                return;
            }
            if (newSelection == null) throw new ArgumentNullException(nameof(newSelection));
            SetSelection(newSelection, activeObjectInstanceID, contextInstanceID, dataModeHint);
        }

        internal static void SetSelection(Object[] newSelection, Object newActiveObject = null, Object newActiveContext = null, DataMode newDataModeHint = default)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.SetSelection");
                return;
            }
            SetFullSelection(newSelection, newActiveObject, newActiveContext, newDataModeHint);
        }

        internal static void SetSelection(Object newActiveObject, Object newActiveContext = null, DataMode newDataModeHint = default)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.SetSelection");
                return;
            }
            int activeObjectId = newActiveObject != null ? newActiveObject.GetInstanceID() : 0;
            int activeContextId = newActiveContext != null ? newActiveContext.GetInstanceID() : 0;
            s_SingleSelectionCache[0] = activeObjectId;
            SetFullSelectionByID(s_SingleSelectionCache, activeObjectId, activeContextId, newDataModeHint);
        }

        internal static void UpdateSelectionMetaData(Object context, DataMode dataModeHint)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.UpdateSelectionMetaData");
                return;
            }
            int contextId = context != null ? context.GetInstanceID() : 0;
            if (s_Context == contextId && s_DataModeHint == dataModeHint) return;
            s_Context = contextId;
            s_DataModeHint = dataModeHint;
            s_Changed = true;
        }

        public static GameObject[] gameObjects => Selected().OfType<GameObject>().ToArray();

        public static Transform[] transforms => GetTransforms(SelectionMode.Unfiltered);

        public static string[] assetGUIDs => CurrentIds().Select(AssignedAssetGuid).Where(guid => guid != null).Distinct().ToArray();

        internal static string[] assetGUIDsDeepSelection
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Selection.assetGUIDsDeepSelection");
                    return Array.Empty<string>();
                }
                var guids = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string[] allPaths = null;
                foreach (var id in CurrentIds())
                {
                    var guid = AssignedAssetGuid(id);
                    if (string.IsNullOrEmpty(guid)) continue;
                    if (seen.Add(guid)) guids.Add(guid);
                    var path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(path) || !AssetDatabase.IsValidFolder(path)) continue;
                    allPaths ??= AssetDatabase.GetAllAssetPaths();
                    string prefix = path + "/";
                    foreach (var childPath in allPaths)
                    {
                        if (!childPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var childGuid = AssetDatabase.AssetPathToGUID(childPath);
                        if (!string.IsNullOrEmpty(childGuid) && seen.Add(childGuid)) guids.Add(childGuid);
                    }
                }
                return guids.ToArray();
            }
        }

        static string AssignedAssetGuid(int id)
        {
            if (Compat.SelectionMutationsMeasured && AssetDatabaseRuntime.TryGetPersistentLocation(id, out var guid, out _))
                return guid;
            var obj = ObjectRegistry.FindById(id);
            return obj != null && AssetDatabaseRuntime.TryGetLocation(obj, out guid, out _) ? guid : null;
        }

        public static int count => Selected().Count();

        [global::Unbound.ImplementedIn(Compat.SelectionMutationsFamily)]
        internal static void Add(int instanceID)
        {
            if (CanMutate(nameof(Add))) AddInstance(instanceID);
        }

        [global::Unbound.ImplementedIn(Compat.SelectionMutationsFamily)]
        internal static void Add(Object obj)
        {
            if (CanMutate(nameof(Add)) && obj != null) AddInstance(obj.GetInstanceID());
        }

        static void AddInstance(int instanceID)
        {
            if (!s_SelectedIds.Contains(instanceID)) instanceIDs = CurrentIds().Append(instanceID).ToArray();
        }

        [global::Unbound.ImplementedIn(Compat.SelectionMutationsFamily)]
        internal static void Remove(int instanceID)
        {
            if (CanMutate(nameof(Remove))) RemoveInstance(instanceID);
        }

        [global::Unbound.ImplementedIn(Compat.SelectionMutationsFamily)]
        internal static void Remove(Object obj)
        {
            if (CanMutate(nameof(Remove)) && obj != null) RemoveInstance(obj.GetInstanceID());
        }

        static void RemoveInstance(int instanceID) => instanceIDs = CurrentIds().Where(id => id != instanceID).ToArray();

        static bool CanMutate(string member)
        {
            if (Compat.SelectionMutationsMeasured) return true;
            Stubs.Ignored("UnityEditor.Selection." + member, "selection mutations are unmeasured for this release family");
            return false;
        }

        public static bool Contains(int instanceID) => s_SelectedIds.Contains(instanceID)
            && (Compat.SelectionMutationsMeasured || Find(instanceID) != null);

        public static bool Contains(Object obj) => Contains(obj.GetInstanceID());

        public static void SetActiveObjectWithContext(Object obj, Object context)
        {
            int id = obj != null ? obj.GetInstanceID() : 0;
            SetActiveSelection(id, context != null ? context.GetInstanceID() : 0, DataMode.Disabled);
        }

        /// <summary>The selected scene objects' transforms (assets are not in the scene).</summary>
        public static Transform[] GetTransforms(SelectionMode mode)
        {
            var result = new List<Transform>();
            foreach (var go in Selected().OfType<GameObject>())
            {
                if (go.IsPersistentAsset) continue;
                if ((mode & SelectionMode.Deep) != 0) result.AddRange(go.GetComponentsInChildren<Transform>(true));
                else result.Add(go.transform);
            }
            if ((mode & SelectionMode.TopLevel) != 0)
                result = result.Where(t => !result.Any(o => o != t && t.IsChildOf(o))).ToList();
            return result.Distinct().ToArray();
        }

        static bool IsObjectEditable(Object obj) => (obj.hideFlags & HideFlags.NotEditable) == 0;

        internal static Object[] GetObjectsMode(SelectionMode mode)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.GetObjectsMode");
                return Array.Empty<Object>();
            }
            bool deepAssets = (mode & SelectionMode.DeepAssets) != 0;
            bool assetsOnly = deepAssets || (mode & SelectionMode.Assets) != 0;
            bool excludePrefab = (mode & SelectionMode.ExcludePrefab) != 0;
            bool editableOnly = (mode & SelectionMode.Editable) != 0;

            var result = new List<Object>();
            var seen = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            string[] allPaths = null;

            void TryAdd(Object candidate)
            {
                if (candidate == null) return;
                if (excludePrefab && PrefabUtility.IsPartOfPrefabAsset(candidate)) return;
                if (editableOnly && !IsObjectEditable(candidate)) return;
                if (seen.Add(candidate)) result.Add(candidate);
            }

            foreach (var obj in Selected())
            {
                if (assetsOnly && !obj.IsPersistentAsset) continue;
                TryAdd(obj);
                if (!deepAssets || !obj.IsPersistentAsset) continue;
                var folderPath = AssetDatabase.GetAssetPath(obj);
                if (string.IsNullOrEmpty(folderPath) || !AssetDatabase.IsValidFolder(folderPath)) continue;
                allPaths ??= AssetDatabase.GetAllAssetPaths();
                string prefix = folderPath + "/";
                foreach (var childPath in allPaths)
                {
                    if (!childPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    TryAdd(AssetDatabase.LoadMainAssetAtPath(childPath));
                }
            }
            return result.ToArray();
        }

        static IEnumerable<Object> Filtered(Type type, SelectionMode mode)
        {
            if (typeof(Component).IsAssignableFrom(type) || type.IsInterface)
            {
                foreach (var t in GetTransforms(mode))
                    if (t.TryGetComponent(type, out var component)) yield return component;
                yield break;
            }
            if (typeof(GameObject).IsAssignableFrom(type))
            {
                foreach (var t in GetTransforms(mode)) yield return t.gameObject;
                yield break;
            }
            var source = Compat.EditorAppSelectionHelpersMeasured ? (IEnumerable<Object>)GetObjectsMode(mode) : Selected();
            foreach (var o in source)
                if (type.IsInstanceOfType(o)) yield return o;
        }

        public static T[] GetFiltered<T>(SelectionMode mode) => Filtered(typeof(T), mode).Cast<T>().ToArray();

        public static Object[] GetFiltered(Type type, SelectionMode mode) => Filtered(type, mode).ToArray();
    }

    /// <summary>Script reloads: every editor domain load ends with afterAssemblyReload, and a session
    /// a script edit restarts raises beforeAssemblyReload before the restart.</summary>
    public static partial class AssemblyReloadEvents
    {
        public delegate void AssemblyReloadCallback();

        public static event AssemblyReloadCallback beforeAssemblyReload;
        public static event AssemblyReloadCallback afterAssemblyReload;

        internal static void RaiseBefore() => Raise(beforeAssemblyReload);

        internal static void RaiseAfter() => Raise(afterAssemblyReload);

        static void Raise(AssemblyReloadCallback callbacks)
        {
            if (callbacks == null) return;
            foreach (AssemblyReloadCallback callback in callbacks.GetInvocationList())
            {
                try { callback(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }
    }

    /// <summary>
    /// Background tasks shown in the Editor's progress window: kept as the native table keeps
    /// them (ids from 1, status, progress, steps, description), without the window.
    /// </summary>
    public static partial class Progress
    {
        sealed class Task
        {
            public int Id;
            public string Name;
            public string Description;
            public Options Options;
            public int ParentId = -1;
            public Status Status = Status.Running;
            public float Progress;
            public int CurrentStep = -1;
            public int TotalSteps = -1;
            public string StepLabel;
            public long Start;
            public long End;
            public long Updated;
            public long RemainingTime = -1;
            public int Priority = (int)UnityEditor.Progress.Priority.Normal;
            public TimeDisplayMode TimeDisplayMode = TimeDisplayMode.ShowRunningTime;
            public Func<bool> CancelCallback;
            public Func<bool, bool> PauseCallback;
        }

        static readonly List<Task> s_Tasks = new List<Task>();
        static readonly List<Action> s_Pending = new List<Action>();
        static int s_NextId = 1;

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            // Drain queued internal Task mutations (which wrap callbacks in Progress closures)
            // before stripping any domain-owned cancel/pause callbacks from s_Tasks.
            ApplyPending();
            lock (s_Tasks)
            {
                for (int i = 0; i < s_Tasks.Count; i++)
                {
                    var task = s_Tasks[i];
                    if (Unbound.Runtime.GameDomain.BelongsTo(task.CancelCallback, oldContext))
                        task.CancelCallback = null;
                    if (Unbound.Runtime.GameDomain.BelongsTo(task.PauseCallback, oldContext))
                        task.PauseCallback = null;
                }
            }
        }

        static Progress() => EditorApplication.InternalUpdate += ApplyPending;

        /// <summary>Changes reach the native table on the Editor's next update (measured: a report
        /// reads back unchanged in the same frame); finished tasks that are not sticky leave it then.</summary>
        static void Later(int id, Action<Task> change)
        {
            lock (s_Tasks) s_Pending.Add(() => { var task = s_Tasks.Find(t => t.Id == id); if (task != null) change(task); });
        }

        static void ApplyPending()
        {
            Action[] pending;
            lock (s_Tasks)
            {
                if (s_Pending.Count == 0) return;
                pending = s_Pending.ToArray();
                s_Pending.Clear();
            }
            foreach (var change in pending) change();
            lock (s_Tasks) s_Tasks.RemoveAll(t => t.Status != Status.Running && t.Status != Status.Paused && (t.Options & Options.Sticky) == 0);
        }

        static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        static Task Get(int id)
        {
            lock (s_Tasks) return s_Tasks.Find(t => t.Id == id);
        }

        public static int Start(string name, string description = null, Options options = Options.None, int parentId = -1)
        {
            if ((options & Options.Unmanaged) == 0) options |= Options.Managed;
            lock (s_Tasks)
            {
                var task = new Task { Id = s_NextId++, Name = name ?? "", Description = description, Options = options, ParentId = parentId, Start = Now };
                task.Updated = task.Start;
                if ((options & Options.Indefinite) != 0) task.Progress = -1f;
                s_Tasks.Add(task);
                return task.Id;
            }
        }

        public static void Finish(int id, Status status = Status.Succeeded) => Later(id, task =>
        {
            task.Status = status;
            task.End = task.Updated = Now;
            if (status == Status.Succeeded) task.Progress = 1f;
        });

        public static int Remove(int id) => Remove(id, false);

        public static int Remove(int id, bool forceSynchronous)
        {
            lock (s_Tasks)
            {
                int removed = s_Tasks.RemoveAll(t => t.Id == id || t.ParentId == id);
                return removed > 0 ? id : -1;
            }
        }

        public static void Report(int id, float progress) => Report(id, progress, null);

        public static void Report(int id, int currentStep, int totalSteps) => Report(id, currentStep, totalSteps, null);

        public static void Report(int id, float progress, string description) => Later(id, task =>
        {
            task.Progress = progress;
            if (description != null) task.Description = description;
            task.Updated = Now;
        });

        public static void Report(int id, int currentStep, int totalSteps, string description) => Later(id, task =>
        {
            task.CurrentStep = currentStep;
            task.TotalSteps = totalSteps;
            task.Progress = totalSteps > 0 ? (float)currentStep / totalSteps : 0f;
            if (description != null) task.Description = description;
            task.Updated = Now;
        });

        public static void SetDescription(int id, string description) => Later(id, task => task.Description = description);

        public static void SetStepLabel(int id, string label)
        {
            var task = Get(id);
            if (task != null) task.StepLabel = label;
        }

        public static bool Cancel(int id)
        {
            var task = Get(id);
            if (task == null) return false;
            if (task.CancelCallback != null && !task.CancelCallback()) return false;
            task.Status = Status.Canceled;
            task.End = Now;
            return true;
        }

        public static void RegisterCancelCallback(int id, Func<bool> callback)
        {
            var task = Get(id);
            if (task != null) task.CancelCallback = callback;
        }

        public static void UnregisterCancelCallback(int id)
        {
            var task = Get(id);
            if (task != null) task.CancelCallback = null;
        }

        public static bool Pause(int id)
        {
            var task = Get(id);
            if (task == null || task.Status != Status.Running) return false;
            if (task.PauseCallback != null && !task.PauseCallback(true)) return false;
            task.Status = Status.Paused;
            return true;
        }

        public static bool Resume(int id)
        {
            var task = Get(id);
            if (task == null || task.Status != Status.Paused) return false;
            if (task.PauseCallback != null && !task.PauseCallback(false)) return false;
            task.Status = Status.Running;
            return true;
        }

        public static void RegisterPauseCallback(int id, Func<bool, bool> callback)
        {
            var task = Get(id);
            if (task != null) task.PauseCallback = callback;
        }

        public static void UnregisterPauseCallback(int id)
        {
            var task = Get(id);
            if (task != null) task.PauseCallback = null;
        }

        public static int GetCount()
        {
            lock (s_Tasks) return s_Tasks.Count;
        }

        public static int GetId(int index)
        {
            lock (s_Tasks) return index >= 0 && index < s_Tasks.Count ? s_Tasks[index].Id : -1;
        }

        public static bool Exists(int id) => Get(id) != null;

        public static float GetProgress(int id) => Get(id)?.Progress ?? 0f;
        public static int GetCurrentStep(int id) => Get(id)?.CurrentStep ?? -1;
        public static int GetTotalSteps(int id) => Get(id)?.TotalSteps ?? -1;
        public static string GetName(int id) => Get(id)?.Name;
        public static string GetDescription(int id) => Get(id)?.Description;
        public static string GetStepLabel(int id) => Get(id)?.StepLabel;
        public static long GetStartDateTime(int id) => Get(id)?.Start ?? 0;
        public static long GetEndDateTime(int id) => Get(id)?.End ?? 0;
        public static long GetUpdateDateTime(int id) => Get(id)?.Updated ?? 0;
        public static int GetParentId(int id) => Get(id)?.ParentId ?? -1;
        public static bool IsCancellable(int id) => Get(id)?.CancelCallback != null;
        public static bool IsPausable(int id) => Get(id)?.PauseCallback != null;
        public static Status GetStatus(int id) => Get(id)?.Status ?? Status.Running;
        public static Options GetOptions(int id) => Get(id)?.Options ?? Options.None;
        public static long GetRemainingTime(int id) => Get(id)?.RemainingTime ?? -1;
        public static int GetPriority(int id) => Get(id)?.Priority ?? 0;
        public static TimeDisplayMode GetTimeDisplayMode(int id) => Get(id)?.TimeDisplayMode ?? TimeDisplayMode.NoTimeShown;

        public static void SetTimeDisplayMode(int id, TimeDisplayMode displayMode)
        {
            var task = Get(id);
            if (task != null) task.TimeDisplayMode = displayMode;
        }

        public static void SetRemainingTime(int id, long seconds)
        {
            var task = Get(id);
            if (task != null) task.RemainingTime = seconds;
        }

        public static void ClearRemainingTime(int id) => SetRemainingTime(id, -1);

        public static void SetPriority(int id, int priority)
        {
            var task = Get(id);
            if (task != null) task.Priority = priority;
        }

        public static void SetPriority(int id, Priority priority) => SetPriority(id, (int)priority);

        public static int GetRunningProgressCount()
        {
            lock (s_Tasks) return s_Tasks.Count(t => t.Status == Status.Running);
        }

        public static bool running => GetRunningProgressCount() > 0;

        [Unbound.EditorFaithful("no window shows the progress details (as the batch-mode Editor)")]
        public static void ShowDetails(bool shouldReposition = true) { }
    }

    public partial class EditorUtility
    {
        static readonly Dictionary<int, int> s_DirtyCounts = new Dictionary<int, int>();

        /// <summary>Marks an object changed: a dirty asset is written by AssetDatabase.SaveAssets
        /// and the Editor's exit (<see cref="AssetFiles"/>).</summary>
        public static void SetDirty(Object target)
        {
            if (target is null) throw new ArgumentNullException(nameof(target));
            if (target == null) return;
            int id = target.GetInstanceID();
            s_DirtyCounts[id] = (s_DirtyCounts.TryGetValue(id, out var n) ? n : 0) + 1;
            s_Dirty.Add(id);
            if (target is AssetImporter importer) importer.PromoteCached();
            // An object of a scene dirties its scene in Edit mode (Scripting API, SetDirty;
            // measured: tests/projects/scenesave second.setDirty).
            if (!EditorApplication.isPlaying && !target.IsPersistentAsset)
            {
                var go = target as GameObject ?? (target as Component)?.gameObject;
                if (go != null && SceneRegistry.Get(go.m_Scene) is SceneData scene) SceneManagement.EditorSceneManager.Dirty(scene);
            }
        }

        /// <summary>Above 0 while an internal write (such as SerializedObject.Apply or AnimationMode
        /// sampling/restore) applies property values through C# setters without wanting setter-level
        /// dirtying or deferred Transform dirtying (separate from <see cref="PrefabRecordTiming.Quiet"/>
        /// so Transform change stamps stay accurate).</summary>
        internal static int SuppressSetterDirty
        {
            get => EditorHooks.SuppressSetterDirtyDepth;
            set => EditorHooks.SuppressSetterDirtyDepth = value;
        }

        internal readonly struct SuppressSetterDirtyScope : IDisposable
        {
            internal static SuppressSetterDirtyScope Begin()
            {
                SuppressSetterDirty++;
                return default;
            }

            public void Dispose() => SuppressSetterDirty--;
        }

        /// <summary>Marks an object dirty without dirtying its scene (engine component/GameObject API
        /// setters in Unity 6000.0.71f1, tests/projects/prefabdirtyapi).</summary>
        internal static void MarkObjectDirty(Object target)
        {
            if (target is null || target == null) return;
            if (ComponentFactory.IsDeserializing || ObjectConstruction.Loading || PrefabRecordTiming.Quiet > 0 || SuppressSetterDirty > 0 || ScriptedImports.Importing) return;
            MarkObjectDirtyDirect(target);
        }

        /// <summary>Marks an object dirty without dirtying its scene or checking deserialization guards
        /// (used when flushing a Transform's deferred dirty state).</summary>
        internal static void MarkObjectDirtyDirect(Object target)
        {
            if (target is null || target == null) return;
            int id = target.GetInstanceID();
            s_DirtyCounts[id] = (s_DirtyCounts.TryGetValue(id, out var n) ? n : 0) + 1;
            s_Dirty.Add(id);
            if (target is AssetImporter importer) importer.PromoteCached();
        }

        static readonly HashSet<int> s_Dirty = new HashSet<int>();

        /// <summary>The instance IDs of the dirty objects.</summary>
        internal static IEnumerable<int> DirtyIds => s_Dirty;

        public static bool IsDirty(Object target) => target != null && IsDirty(target.GetInstanceID());

        public static bool IsDirty(int instanceID) => s_Dirty.Contains(instanceID);

        public static void ClearDirty(Object target)
        {
            if (target is null) throw new ArgumentNullException(nameof(target));
            if (target == null) return;
            if (target is Transform tr) tr.ClearPendingDirty();
            s_Dirty.Remove(target.GetInstanceID());
            s_DirtyCounts.Remove(target.GetInstanceID());
        }

        /// <summary>Removes a destroyed object's instance ID from dirty tracking so dead IDs do not accumulate.</summary>
        internal static void ForgetDestroyed(int instanceID)
        {
            s_Dirty.Remove(instanceID);
            s_DirtyCounts.Remove(instanceID);
        }

        /// <summary>Makes an object clean again with the dirty count it had (changes the Editor
        /// makes without dirtying the object).</summary>
        internal static void RestoreClean(Object target, int dirtyCount) => RestoreDirtyState(target, false, dirtyCount);

        internal static void RestoreDirtyState(Object target, bool dirty, int dirtyCount)
        {
            if (target is null) return;
            if (!dirty && target is Transform tr) tr.ClearPendingDirty();
            int id = target.GetInstanceID();
            if (dirty) s_Dirty.Add(id);
            else s_Dirty.Remove(id);
            if (dirtyCount > 0) s_DirtyCounts[id] = dirtyCount;
            else s_DirtyCounts.Remove(id);
        }

        /// <summary>Restores a dirty object's dirty flag and count across a domain reload handoff.</summary>
        internal static void RestoreDirty(Object target, int dirtyCount)
        {
            if (target is null || target == null) return;
            int id = target.GetInstanceID();
            s_Dirty.Add(id);
            s_DirtyCounts[id] = dirtyCount > 0 ? dirtyCount : 1;
        }

        /// <summary>Runs an asset file's load callbacks (Awake, OnEnable, OnValidate of its objects):
        /// what they mark dirty among <paramref name="objects"/>, the file's own, is not a change, and
        /// those objects stay as clean as they were, whatever the callbacks set (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/urprendererwrites: a URP renderer whose OnEnable reloads
        /// a missing resource, script assets that call SetDirty from Awake, OnEnable or OnValidate,
        /// with a field changed or not, and a prefab's behaviour from OnValidate, are clean after their
        /// load, at a first open and in a later session, and not written). Unmeasured: objects of
        /// other files the callbacks mark (they keep their dirtiness), loads in Edit mode, the
        /// dirty count (left as it was), and the other users of the same load (asset bundles,
        /// serialized files read and forgotten, a VFX graph's models), which are treated alike.</summary>
        internal static void LoadCallbacks(ICollection<Object> objects, Action callbacks)
        {
            var before = new Dictionary<Object, (bool Dirty, int Count, bool Pending)>(objects.Count, ReferenceEqualityComparer.Instance);
            foreach (var o in objects)
                if (o is not null)
                {
                    int id = o.GetInstanceID();
                    bool pending = o is Transform tr && tr.m_PendingDirty;
                    before[o] = (IsDirty(id), s_DirtyCounts.TryGetValue(id, out var c) ? c : 0, pending);
                }
            try { callbacks(); }
            finally
            {
                foreach (var (o, state) in before)
                {
                    if (o == null || state.Dirty) continue;
                    int id = o.GetInstanceID();
                    int nowCount = s_DirtyCounts.TryGetValue(id, out var c) ? c : 0;
                    if (nowCount > state.Count) RestoreClean(o, state.Count);
                    else if (!state.Pending && o is Transform tr && tr.m_PendingDirty) tr.ClearPendingDirty();
                }
            }
        }

        public static int GetDirtyCount(int instanceID)
        {
            if (Transform.HasPendingDirty && ObjectRegistry.FindById(instanceID) is Transform tr)
                tr.FlushPendingDirty();
            return s_DirtyCounts.TryGetValue(instanceID, out var n) ? n : 0;
        }

        public static int GetDirtyCount(Object target)
        {
            if (target == null) return 0;
            if (target is Transform tr) tr.FlushPendingDirty();
            return s_DirtyCounts.TryGetValue(target.GetInstanceID(), out var n) ? n : 0;
        }

        /// <summary>Script compilation succeeded: the game would not run otherwise.</summary>
        [Unbound.EditorFaithful("measured: tests/projects/editor env.scriptCompilationFailed")]
        public static bool scriptCompilationFailed => false;

        static bool s_AudioMasterMute;

        public static bool audioMasterMute
        {
            get => s_AudioMasterMute;
            set
            {
                if (value == s_AudioMasterMute) return;
                s_AudioMasterMute = value;
                if (Compat.EditorJsonBuildHelpersMeasured)
                    NotifyAudioMasterMuteChanged(value);
            }
        }

        /// <summary>An object's enabled state as its inspector toggle shows it: 1 or 0, or -1 when it
        /// has no toggle. A script's behaviour has one only when it (or a script base class) has
        /// Start (a coroutine too), Update, FixedUpdate, LateUpdate, OnGUI, OnEnable, OnDisable,
        /// OnRenderImage or OnAudioFilterRead; a GameObject answers whether it is active in the
        /// hierarchy. Matches the Unity 6000.0.71f1 Editor (tests/projects/editortitlebar
        /// objectEnabled, objectEnabled/functions with 33 event functions, objectEnabled/gameObjects).</summary>
        public static int GetObjectEnabled(Object target) => target switch
        {
            // Other families keep the unmeasured answer: every behaviour's enabled state, none for a GameObject.
            _ when !Compat.EditorTitlebarMeasured => target switch
            {
                Behaviour b => b.enabled ? 1 : 0,
                Renderer r => r.enabled ? 1 : 0,
                Collider c => c.enabled ? 1 : 0,
                _ => -1,
            },
            MonoBehaviour m => HasEnabledToggle(m.GetType()) ? (m.enabled ? 1 : 0) : -1,
            Behaviour b => b.enabled ? 1 : 0,
            Renderer r => r.enabled ? 1 : 0,
            Collider c => c.enabled ? 1 : 0,
            GameObject g => g.activeInHierarchy ? 1 : 0,
            _ => -1,
        };

        static readonly Dictionary<Type, bool> s_HasEnabledToggle = new Dictionary<Type, bool>();

        internal static void ClearTypeCaches() => s_HasEnabledToggle.Clear();
        static readonly Type[] s_AudioFilterParameters = { typeof(float[]), typeof(int) };

        /// <summary>Whether a script's behaviours have the enabled toggle (measured: none for Awake,
        /// OnDestroy, OnValidate, Reset, the gizmo, camera, visibility, application, animator,
        /// mouse and hierarchy messages).</summary>
        static bool HasEnabledToggle(Type type)
        {
            if (s_HasEnabledToggle.TryGetValue(type, out bool has)) return has;
            var m = Unbound.Runtime.ScriptMessages.For(type);
            has = m.Start != null || m.StartCoroutine != null || m.Update != null || m.FixedUpdate != null
                || m.LateUpdate != null || m.OnGUI != null || m.OnEnable != null || m.OnDisable != null
                || m.OnRenderImage != null
                || Unbound.Runtime.ScriptMessages.Find(type, "OnAudioFilterRead", s_AudioFilterParameters) != null;
            return s_HasEnabledToggle[type] = has;
        }

        public static void SetObjectEnabled(Object target, bool enabled)
        {
            switch (target)
            {
                case Behaviour b: b.enabled = enabled; break;
                // Its own active state (tests/projects/editortitlebar script/gameObject.up).
                case GameObject g when Compat.EditorTitlebarMeasured: g.SetActive(enabled); break;
                case Renderer r: r.enabled = enabled; break;
                case Collider c: c.enabled = enabled; break;
            }
        }

        /// <summary>Bytes as the Editor prints them (measured): "511 B", "0.5 KB", "1.5 MB", "0.50 GB",
        /// a unit from half of it on.</summary>
        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) return "Unknown";
            if (bytes < 512) return bytes + " B";
            if (bytes < 524288) return (bytes / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " KB";
            if (bytes < 536870912) return (bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1073741824.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        }

        public static string FormatBytes(int bytes) => FormatBytes((long)bytes);

        internal static GameObject Internal_CreateGameObjectWithHideFlags(string name, HideFlags flags)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.Internal_CreateGameObjectWithHideFlags");
                return default;
            }
            return GameObject.CreateBareWithHideFlags(name, flags);
        }

        public static GameObject CreateGameObjectWithHideFlags(string name, HideFlags flags, params Type[] components)
        {
            if (Compat.EditorUtilsProgramMeasured)
            {
                var raw = Internal_CreateGameObjectWithHideFlags(name, flags);
                raw.AddComponent(typeof(Transform));
                if (components != null)
                    foreach (Type t in components)
                        raw.AddComponent(t);
                return raw;
            }
            var go = new GameObject(name, components);
            go.hideFlags = flags;
            return go;
        }

        public static void CopySerializedIfDifferent(Object source, Object dest) => CopySerialized(source, dest);

        public static void CopySerializedManagedFieldsOnly(object source, object dest)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (dest == null) throw new ArgumentNullException(nameof(dest));
            JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(source), dest);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static void RequestScriptReload() => EditorApplication.RequestScriptReload();

        [Unbound.EditorFaithful("Unbound's Editor runs natively, not under Rosetta")]
        public static bool IsRunningUnderCPUEmulation() => false;

        [Unbound.EditorFaithful("the default parent only applies to objects created from the Hierarchy and GameObject menus, which Unbound's Editor has none of")]
        public static void SetDefaultParentObject(GameObject defaultParentObject) { }

        [Unbound.EditorFaithful("the default parent only applies to objects created from the Hierarchy and GameObject menus, which Unbound's Editor has none of")]
        public static void ClearDefaultParentObject() { }
    }
}
