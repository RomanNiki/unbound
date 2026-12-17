using System;
using System.Collections.Generic;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// The Editor's undo stack, in Play mode (tests/projects/editor measured it): operations are
    /// recorded into the current group (0 when Play mode starts; editor code increments it), a
    /// group is named by <see cref="SetCurrentGroupName"/> else by its operations: a created
    /// object's record over an added component's over the others (object and property records),
    /// the latest of equal rank (tests/projects/serializedundo priority.*, records.*). Object and
    /// property records name it only once Undo's records are flushed (the end of the frame,
    /// FlushUndoRecordObjects, a new group, an undo or a redo; until then the current group name is
    /// the last named group's), undo and redo apply a whole group and each advances the current
    /// group by one, and new operations drop what could be redone. Object state is the serialized state Unbound models (script fields,
    /// GameObject and Transform properties, enabled flags). Recreating destroyed objects on undo is
    /// not supported and says so.
    /// </summary>
    public partial class Undo
    {
        public delegate void UndoRedoCallback();
        public delegate void UndoRedoEventCallback(in UndoRedoInfo undo);
        public delegate void WillFlushUndoRecord();

        public static UndoRedoCallback undoRedoPerformed;
        public static UndoRedoEventCallback undoRedoEvent;
        public static WillFlushUndoRecord willFlushUndoRecord;

        sealed class Group
        {
            public int Index;
            public string Name;
            public readonly List<Operation> Operations = new List<Operation>();
            public string DisplayName => Name ?? Naming(publishedOnly: false) ?? "";

            /// <summary>The name the group shows before an undo: its own, else its naming flushed
            /// operation's; null while it has neither.</summary>
            public string PublishedName => Name ?? Naming(publishedOnly: true);

            // The operation of highest rank names the group, the latest of them.
            string Naming(bool publishedOnly)
            {
                Operation naming = null;
                foreach (var operation in Operations)
                    if ((!publishedOnly || operation.Published) && (naming == null || operation.NameRank >= naming.NameRank)) naming = operation;
                return naming?.Name;
            }

            public void Publish()
            {
                int batch = ++s_Batch;
                foreach (var operation in Operations) operation.Publish(batch);
            }
        }

        abstract class Operation
        {
            public string Name;
            /// <summary>Flushed: the operation names its group.</summary>
            public bool Published;
            /// <summary>How the operation ranks for naming its group: created objects 2, added
            /// components 1, the others 0.</summary>
            public int NameRank;
            public abstract void Undo();
            public abstract void Redo();
            /// <summary>Notes the changes the operation made (done or redone), or its undo made.</summary>
            public virtual void NoteChanges(bool undone) { }
            public virtual bool Concerns(Object o) => false;

            /// <summary>Which entry of Undo.GetRecords the operation is part of: recorded objects
            /// and properties get the number of the flush that found them changed, and those of one
            /// flush (or of one RegisterCompleteObjectUndo or RegisterFullObjectHierarchyUndo call)
            /// that follow each other are one entry; <see cref="Unlisted"/> until then. Other
            /// operations are entries of their own (<see cref="OwnEntries"/>).</summary>
            public int Batch = OwnEntries;
            public const int OwnEntries = -1, Unlisted = 0;

            /// <summary>A flush reached the operation: it names its group, and a recorded object
            /// that changed is listed from now on.</summary>
            public void Publish(int batch)
            {
                if (Published) return;
                Published = true;
                if (Batch == Unlisted && ChangedSinceRecorded) Batch = batch;
            }

            protected virtual bool ChangedSinceRecorded => true;

            /// <summary>The operation's own entries of Undo.GetRecords.</summary>
            public virtual void List(List<string> entries) => entries.Add(Name);
        }

        /// <summary>The last flush or complete registration numbered (<see cref="Operation.Batch"/>).</summary>
        static int s_Batch;

        static readonly List<Group> s_Undo = new List<Group>();
        static readonly List<Group> s_Redo = new List<Group>();
        static int s_Current;
        static bool s_Processing;

        public static bool isProcessing => s_Processing;
        internal static bool HasUndo() => s_Undo.Count > 0;
        internal static bool HasRedo() => s_Redo.Count > 0;

        static Group Current(bool create)
        {
            if (s_Undo.Count > 0 && s_Undo[^1].Index == s_Current) return s_Undo[^1];
            if (!create) return null;
            var group = new Group { Index = s_Current };
            s_Undo.Add(group);
            return group;
        }

        static void Add(Operation operation)
        {
            if (s_Processing) return;
            operation.NoteChanges(undone: false);
            s_Redo.Clear();
            Current(true).Operations.Add(operation);
            // Object and property records name their group once flushed; complete-object
            // registrations and other operations name their group at once (tests/projects/editor
            // undo.f0, tests/projects/terrainpaintcontext tpue.undo.*).
            if ((operation is StateOperation || operation is PropertiesOperation)
                && (!Unbound.Runtime.Compat.EditorTerrainPaintContextMeasured || operation.Batch == Operation.Unlisted))
                s_Unpublished.Add(operation);
            else operation.Published = true;
            if (operation is StateOperation state) s_Unflushed.Add(state);
        }

        /// <summary>Recordings whose object may have changed since: a flush marks the changed ones
        /// dirty (EditorUtility.SetDirty), which dirties their scene (measured:
        /// tests/projects/scenesave second.undo).</summary>
        static readonly List<StateOperation> s_Unflushed = new List<StateOperation>();

        /// <summary>Operations recorded since the last flush: they name their group from it on.</summary>
        static readonly List<Operation> s_Unpublished = new List<Operation>();

        /// <summary>Marks the objects recorded since the last flush dirty when they changed, and
        /// passes the property changes recorded since to Undo.postprocessModifications (a handler's
        /// exception is logged, the flush goes on; what the handlers return changes no value:
        /// measured, tests/projects/scenesave filter.*, throw.*).</summary>
        internal static void FlushDirtiness()
        {
            PublishRecords();
            foreach (var state in s_Unflushed)
            {
                state.DirtyIfChanged();
                // A recorded object's prefab instance takes its changes (scenesave modification-timing undo.flushed).
                Unbound.Runtime.PrefabInstances.QueueRecord(state.Target);
            }
            Unbound.Runtime.PrefabInstances.RecordPending();
            s_Unflushed.Clear();
            if (s_Recorded.Count == 0) return;
            var recorded = s_Recorded.ToArray();
            s_Recorded.Clear();
            if (postprocessModifications == null) return;
            try { InvokePostprocessModifications(recorded); }
            catch (Exception e) { Debug.LogException(e); }
        }

        static readonly List<UndoPropertyModification> s_Recorded = new List<UndoPropertyModification>();

        internal static void ClearForDomainReload()
        {
            s_Undo.Clear();
            s_Redo.Clear();
            s_Unflushed.Clear();
            s_Unpublished.Clear();
            s_Recorded.Clear();
        }

        /// <summary>Property changes a recorded edit made, for the next flush.</summary>
        internal static void QueueModifications(UndoPropertyModification[] modifications) => s_Recorded.AddRange(modifications);

        public static int GetCurrentGroup() => s_Current;

        public static string GetCurrentGroupName()
        {
            for (int i = s_Undo.Count - 1; i >= 0; i--)
                if (s_Undo[i].PublishedName is { } name) return name;
            return "";
        }

        public static void SetCurrentGroupName(string name) => Current(true).Name = name;

        /// <summary>Closes the current group: its records name it from now on (tests/projects/serializedundo
        /// split.applied).</summary>
        public static void IncrementCurrentGroup()
        {
            PublishRecords();
            s_Current++;
        }

        static void PublishRecords()
        {
            if (s_Unpublished.Count == 0) return;
            int batch = ++s_Batch;
            foreach (var operation in s_Unpublished) operation.Publish(batch);
            s_Unpublished.Clear();
        }

        // ------------------------------------------------------------------ the record list

        /// <summary>The name a recorded object's entry has when its record was given none.</summary>
        const string UnnamedRecord = "Record Modification";

        /// <summary>
        /// The entries of the undo and redo lists, oldest first (the next to redo first). An entry
        /// is not a group: a group's name set by SetCurrentGroupName is one; the objects and
        /// properties recorded in a group that one flush found changed are one, named by the last
        /// of them (an unchanged or unflushed record is none); a complete object or hierarchy
        /// registration is one at once; a registered created object is two, an object destroyed
        /// through Undo a selection clear and its own; other operations are one each. Matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/scenesave scene-api-rest undo.*. Not measured:
        /// selection changes, a group named after its records were listed, created objects that
        /// are no GameObject, records of several objects registered complete in one call, a
        /// destroyed component, and a group flushed more than once with nothing between (two
        /// entries here: the measured groups had one flush each, so one entry per flush is not
        /// told apart from one per run of records).
        /// </summary>
        internal static void GetRecords(List<string> undoRecords, List<string> redoRecords)
        {
            if (undoRecords == null || redoRecords == null) throw new NullReferenceException("List must be non-null.");
            undoRecords.Clear();
            redoRecords.Clear();
            foreach (var group in s_Undo) AddEntries(group, undoRecords);
            for (int i = s_Redo.Count - 1; i >= 0; i--) AddEntries(s_Redo[i], redoRecords);
        }

        /// <summary>Both lists in one, and how many of its entries can be undone.</summary>
        internal static void GetRecords(List<string> undoRecords, out int undoCursor)
        {
            if (undoRecords == null) throw new NullReferenceException("List must be non-null.");
            undoRecords.Clear();
            foreach (var group in s_Undo) AddEntries(group, undoRecords);
            undoCursor = undoRecords.Count;
            for (int i = s_Redo.Count - 1; i >= 0; i--) AddEntries(s_Redo[i], undoRecords);
        }

        static void AddEntries(Group group, List<string> entries)
        {
            if (group.Name != null) entries.Add(group.Name);
            int batch = Operation.OwnEntries;
            foreach (var operation in group.Operations)
            {
                // A record that is not listed (unchanged, or not flushed yet) does not part the
                // records of one flush around it.
                if (operation.Batch == Operation.Unlisted) continue;
                if (operation.Batch == Operation.OwnEntries) operation.List(entries);
                else
                {
                    string name = string.IsNullOrEmpty(operation.Name) ? UnnamedRecord : operation.Name;
                    if (operation.Batch == batch) entries[^1] = name;
                    else entries.Add(name);
                }
                batch = operation.Batch;
            }
        }

        // ------------------------------------------------------------------ recording

        public static void RecordObject(Object objectToUndo, string name)
        {
            if (objectToUndo == null) return;
            Add(new StateOperation(objectToUndo, name));
        }

        /// <summary>A record listed at once, whether or not its object changes afterwards.</summary>
        static void RecordComplete(Object objectToUndo, string name, int batch, bool suppressChangeEvent = false, GameObject hierarchyRoot = null)
        {
            if (objectToUndo == null) return;
            Add(new StateOperation(objectToUndo, name) { Batch = batch, SuppressChangeEvent = suppressChangeEvent, HierarchyRoot = hierarchyRoot });
        }

        /// <summary>The record SerializedObject.ApplyModifiedProperties makes of its targets before
        /// it writes them: the properties it changes, whose values an undo restores and a redo sets
        /// again, leaving the others as they are then (tests/projects/serializedundo without.*).</summary>
        internal static void RecordApply(Object[] targets, SerializedNode[] befores, List<string> paths, string name)
        {
            var operation = new PropertiesOperation { Name = name, Targets = (Object[])targets.Clone(), Befores = befores, Paths = paths, Batch = Operation.Unlisted };
            Add(operation);
        }

        public static void RecordObjects(Object[] objectsToUndo, string name)
        {
            if (objectsToUndo == null) return;
            foreach (var o in objectsToUndo) RecordObject(o, name);
        }

        public static void RegisterCompleteObjectUndo(Object objectToUndo, string name) => RecordComplete(objectToUndo, name, ++s_Batch);

        public static void RegisterCompleteObjectUndo(Object[] objectsToUndo, string name)
        {
            if (objectsToUndo == null) return;
            int batch = ++s_Batch;
            foreach (var o in objectsToUndo) RecordComplete(o, name, batch);
        }

        public static void RegisterFullObjectHierarchyUndo(Object objectToUndo, string name)
        {
            var go = objectToUndo as GameObject ?? (objectToUndo as Component)?.gameObject;
            int batch = ++s_Batch;
            if (go == null)
            {
                RecordComplete(objectToUndo, name, batch);
                return;
            }
            bool measured = Compat.EditorMenusEventsMeasured;
            bool first = true;
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
            {
                RecordComplete(t.gameObject, name, batch, suppressChangeEvent: measured && !first, hierarchyRoot: measured && first ? go : null);
                first = false;
                foreach (var c in t.GetComponents<Component>())
                    RecordComplete(c, name, batch, suppressChangeEvent: measured);
            }
        }

        [global::System.@ObsoleteAttribute("Use Undo.RegisterFullObjectHierarchyUndo(Object, string) instead")] public static void RegisterFullObjectHierarchyUndo(Object objectToUndo) => RegisterFullObjectHierarchyUndo(objectToUndo, "Full Object Hierarchy");

        public static void RegisterCreatedObjectUndo(Object objectToUndo, string name)
        {
            if (objectToUndo == null) return;
            // Records made before it are listed before it (scenesave scene-api-rest
            // undo.kind.recordThenCreated, whose record had changed by then). Only their naming
            // and listing is brought forward: whether the Editor also flushes them here
            // (willFlushUndoRecord, dirtiness), and what it lists of a record whose object
            // changes only afterwards (nothing here), is not measured.
            PublishRecords();
            var operation = CreatedOperation.Of(objectToUndo, name);
            operation.NameRank = 2;
            operation.Registered = true;
            Add(operation);
        }

        public static Component AddComponent(GameObject gameObject, Type type)
        {
            if (gameObject == null) throw new ArgumentNullException(nameof(gameObject));
            var component = gameObject.AddComponent(type);
            if (component != null)
            {
                var operation = CreatedOperation.Of(component, "Add " + type.Name);
                operation.NameRank = 1;
                Add(operation);
            }
            return component;
        }

        public static T AddComponent<T>(GameObject gameObject) where T : Component => (T)AddComponent(gameObject, typeof(T));

        public static void DestroyObjectImmediate(Object objectToUndo)
        {
            if (objectToUndo == null) return;
            var go = objectToUndo as GameObject;
            var description = $"{objectToUndo.GetType().Name} '{objectToUndo.name}'";
            var id = ObjectChangeEvents.Id(objectToUndo);
            var parentId = go != null ? ObjectChangeEvents.ParentId(go.transform.parent) : 0;
            var ownerId = objectToUndo is Component component ? ObjectChangeEvents.Id(component.gameObject) : 0;
            var scene = ObjectChangeEvents.SceneOf(objectToUndo);
            var assetGuid = go == null && !(objectToUndo is Component) ? ObjectChangeEvents.AssetGuid(objectToUndo) : default;
            var snapshot = ObjectSnapshot.Capture(objectToUndo);
            Object.DestroyImmediate(objectToUndo);
            if (!objectToUndo.m_Destroyed) return;
            Add(new DestroyedOperation
            {
                Description = description, Name = "Destroy Object", Target = objectToUndo,
                Snapshot = snapshot,
                Id = id, ParentId = parentId,
                OwnerId = ownerId,
                Scene = scene,
                AssetGuid = assetGuid,
            });
        }

        public static void SetTransformParent(Transform transform, Transform newParent, string name) =>
            SetTransformParent(transform, newParent, true, name);

        public static void SetTransformParent(Transform transform, Transform newParent, bool worldPositionStays, string name)
        {
            if (transform == null) throw new ArgumentNullException(nameof(transform));
            var operation = new ParentOperation { Target = transform, Before = transform.parent, After = newParent, Name = name, BeforeScene = transform.gameObject.scene };
            operation.State = new StateOperation(transform, name);
            transform.SetParent(newParent, worldPositionStays);
            Add(operation);
        }

        public static void MoveGameObjectToScene(GameObject go, Scene scene, string name)
        {
            if (go == null) throw new ArgumentNullException(nameof(go));
            var beforeScene = go.scene;
            var beforeParent = go.transform.parent;
            SceneManager.MoveGameObjectToScene(go, scene);
            if (Compat.EditorMenusEventsMeasured)
                Add(new MoveSceneOperation
                {
                    Target = go,
                    BeforeScene = beforeScene,
                    AfterScene = go.scene,
                    BeforeParentId = ObjectChangeEvents.ParentId(beforeParent),
                    AfterParentId = ObjectChangeEvents.ParentId(go.transform.parent),
                    Name = name,
                });
        }

        /// <summary>Moves <paramref name="transform"/> to <paramref name="siblingIndex"/> and records
        /// an undoable sibling-order operation (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/prefabdebug undo.sib.*).</summary>
        public static void SetSiblingIndex(Transform transform, int siblingIndex, string name)
        {
            if (transform == null) throw new ArgumentNullException(nameof(transform));
            int before = transform.GetSiblingIndex();
            transform.SetSiblingIndex(siblingIndex);
            int after = transform.GetSiblingIndex();
            if (transform.gameObject.scene.Data is SceneData scene)
                SceneManagement.EditorSceneManager.Dirty(scene);
            Add(new SiblingIndexOperation { Target = transform, Before = before, After = after, Name = name });
        }

        /// <summary>A selection change (the Editor records them as undoable).</summary>
        internal static void RecordSelection(int[] before, int beforeActive, int beforeContext, DataMode beforeDataMode,
            int[] after, int afterActive, int afterContext, DataMode afterDataMode)
        {
            // Selection changes in one group make one operation, named by the latest.
            var group = Current(false);
            if (group != null && group.Operations.Count > 0 && group.Operations[^1] is SelectionOperation last)
            {
                last.After = after;
                last.AfterActive = afterActive;
                last.AfterContext = afterContext;
                last.AfterDataMode = afterDataMode;
                last.Name = after.Length > 1 ? "Select Multiple from Project" : "Selection Change";
                return;
            }
            Add(new SelectionOperation
            {
                Before = before, BeforeActive = beforeActive, BeforeContext = beforeContext, BeforeDataMode = beforeDataMode,
                After = after, AfterActive = afterActive, AfterContext = afterContext, AfterDataMode = afterDataMode,
                Name = after.Length > 1 ? "Select Multiple from Project" : "Selection Change",
            });
        }

        public delegate UndoPropertyModification[] PostprocessModifications(UndoPropertyModification[] modifications);

        /// <summary>Called, when Undo's records are flushed, with the property changes recorded
        /// edits (SerializedObject's ApplyModifiedProperties) made; what it returns changes neither
        /// the values nor the undo records.</summary>
        public static PostprocessModifications postprocessModifications;

        internal static UndoPropertyModification[] InvokePostprocessModifications(UndoPropertyModification[] modifications)
        {
            var callback = postprocessModifications;
            if (callback == null) return modifications;
            // Each handler takes what the one before returned.
            foreach (PostprocessModifications handler in callback.GetInvocationList()) modifications = handler(modifications);
            return modifications;
        }

        public static void FlushUndoRecordObjects()
        {
            willFlushUndoRecord?.Invoke();
            FlushDirtiness();
        }

        // ------------------------------------------------------------------ undo, redo

        public static void PerformUndo()
        {
            if (s_Undo.Count == 0) return;
            var group = s_Undo[^1];
            s_Undo.RemoveAt(s_Undo.Count - 1);
            group.Publish();
            Apply(group, redo: false);
            s_Redo.Add(group);
            s_Current++;
            Notify(group, false);
        }

        public static void PerformRedo()
        {
            if (s_Redo.Count == 0) return;
            var group = s_Redo[^1];
            s_Redo.RemoveAt(s_Redo.Count - 1);
            Apply(group, redo: true);
            s_Undo.Add(group);
            s_Current++;
            Notify(group, true);
        }

        static void Apply(Group group, bool redo)
        {
            s_Processing = true;
            try
            {
                if (redo)
                    foreach (var o in group.Operations)
                    {
                        Run(o.Redo);
                        o.NoteChanges(undone: false);
                    }
                else
                    for (int i = group.Operations.Count - 1; i >= 0; i--)
                    {
                        Run(group.Operations[i].Undo);
                        group.Operations[i].NoteChanges(undone: true);
                    }
            }
            finally
            {
                s_Processing = false;
            }
        }

        static void Run(Action action)
        {
            try { action(); }
            catch (Exception e) { Debug.LogException(e); }
        }

        internal enum UndoRedoType
        {
            Undo = 0,
            Redo = 1,
        }

        /// <summary>Raised when a selection change is undone or redone (Unity 6000.0).</summary>
        internal static event Action<UndoRedoType> selectionUndoRedoPerformed;

        static void OnSelectionUndo(bool redo)
        {
            var handlers = selectionUndoRedoPerformed;
            if (handlers != null) Run(() => handlers(redo ? UndoRedoType.Redo : UndoRedoType.Undo));
        }

        static void Notify(Group group, bool redo)
        {
            var info = new UndoRedoInfo { undoName = group.DisplayName, undoGroup = group.Index, isRedo = redo };
            if (undoRedoPerformed != null)
                foreach (UndoRedoCallback callback in undoRedoPerformed.GetInvocationList()) Run(() => callback());
            if (undoRedoEvent != null)
                foreach (UndoRedoEventCallback callback in undoRedoEvent.GetInvocationList()) Run(() => callback(in info));
        }

        public static void CollapseUndoOperations(int groupIndex)
        {
            Group into = null;
            for (int i = 0; i < s_Undo.Count; i++)
            {
                if (s_Undo[i].Index < groupIndex) continue;
                if (into == null) { into = s_Undo[i]; continue; }
                // A group that takes later groups keeps its name (tests/projects/editor undo.f2).
                into.Name ??= into.PublishedName;
                into.Operations.AddRange(s_Undo[i].Operations);
                into.Name ??= s_Undo[i].Name;
                s_Undo.RemoveAt(i--);
            }
        }

        public static void RevertAllInCurrentGroup()
        {
            var group = Current(false);
            if (group == null) return;
            s_Undo.Remove(group);
            Apply(group, redo: false);
        }

        public static void RevertAllDownToGroup(int group)
        {
            while (s_Undo.Count > 0 && s_Undo[^1].Index >= group)
            {
                var top = s_Undo[^1];
                s_Undo.RemoveAt(s_Undo.Count - 1);
                Apply(top, redo: false);
            }
        }

        public static void ClearAll()
        {
            s_Undo.Clear();
            s_Redo.Clear();
            s_Unpublished.Clear();
        }

        public static void ClearUndo(Object identifier)
        {
            foreach (var group in s_Undo.Concat(s_Redo)) group.Operations.RemoveAll(o => o.Concerns(identifier));
        }

        /// <summary>An operation Unbound's own editing code undoes and redoes (a prefab apply).</summary>
        internal static void RegisterOperation(string name, Action undo, Action redo) =>
            Add(new CustomOperation { Name = name, UndoAction = undo, RedoAction = redo });

        // ------------------------------------------------------------------ operations

        /// <summary>Properties of objects, set back to their values before (undo) or after (redo).</summary>
        sealed class PropertiesOperation : Operation
        {
            public Object[] Targets;
            public SerializedNode[] Befores;
            public SerializedNode[] Afters;
            public List<string> Paths;

            public override void Undo()
            {
                Afters = new SerializedNode[Targets.Length];
                for (int i = 0; i < Targets.Length; i++)
                    if (Targets[i] != null && Befores[i] != null)
                    {
                        Afters[i] = SerializedObject.ReadRoot(Targets[i]);
                        Write(Targets[i], Befores[i]);
                    }
            }

            public override void Redo()
            {
                if (Afters == null) return;
                for (int i = 0; i < Targets.Length; i++)
                    if (Targets[i] != null && Afters[i] != null) Write(Targets[i], Afters[i]);
            }

            // The paths' values from a state, over the object's current data.
            void Write(Object target, SerializedNode state)
            {
                var current = SerializedObject.ReadRoot(target);
                foreach (var path in Paths)
                {
                    var from = SerializedTree.Find(state, path);
                    var to = SerializedTree.Find(current, path);
                    if (from != null && to != null) SerializedTree.CopyData(to, from);
                }
                SerializedObject.WriteRoot(target, current);
            }

            public override bool Concerns(Object o) => Array.IndexOf(Targets, o) >= 0;

            public override void NoteChanges(bool undone)
            {
                // The apply publishes its own changes; an undo or redo publishes the targets'.
                if (!s_Processing) return;
                foreach (var target in Targets)
                    if (target != null) ObjectChangeEvents.NoteProperties(target);
            }
        }

        sealed class CustomOperation : Operation
        {
            public Action UndoAction, RedoAction;
            public override void Undo() => UndoAction();
            public override void Redo() => RedoAction();
        }

        /// <summary>An object's state before an operation; undo restores it (after keeping the
        /// state it replaces for redo).</summary>
        sealed class StateOperation : Operation
        {
            readonly Object m_Target;
            internal Object Target => m_Target;
            readonly ObjectState m_Before;
            ObjectState m_After;
            internal bool SuppressChangeEvent;
            internal GameObject HierarchyRoot;

            internal StateOperation(Object target, string name)
            {
                m_Target = target;
                Name = name;
                m_Before = ObjectState.Capture(target);
                Batch = Unlisted;
            }

            protected override bool ChangedSinceRecorded => m_Target != null && !m_Before.SameAs(ObjectState.Capture(m_Target));

            public override void Undo()
            {
                if (m_Target == null) return;
                m_After = ObjectState.Capture(m_Target);
                m_Before.Restore(m_Target);
            }

            public override void Redo()
            {
                if (m_Target != null) m_After?.Restore(m_Target);
            }

            public override bool Concerns(Object o) => m_Target == o;

            internal void DirtyIfChanged()
            {
                if (m_Target != null && !m_Before.SameAs(ObjectState.Capture(m_Target))) EditorUtility.SetDirty(m_Target);
            }

            /// <summary>A recording publishes a change only when the object changed by the time the
            /// changes are published; a complete-object registration publishes unconditionally
            /// (tests/projects/editormenusevents oce.completeUndo); an undo or redo publishes when
            /// the states it swaps differ.</summary>
            public override void NoteChanges(bool undone)
            {
                if (SuppressChangeEvent) return;
                if (HierarchyRoot != null)
                {
                    if (ObjectChangeEvents.Listening)
                        ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructureHierarchy,
                            new ChangeGameObjectStructureHierarchyEventArgs(ObjectChangeEvents.Id(HierarchyRoot), HierarchyRoot.scene));
                    return;
                }
                if (!s_Processing)
                {
                    if (Compat.EditorMenusEventsMeasured && Batch != Unlisted)
                        ObjectChangeEvents.NoteProperties(m_Target);
                    else
                        ObjectChangeEvents.NoteProperties(m_Target, () => m_Target != null && !m_Before.SameAs(ObjectState.Capture(m_Target)));
                }
                else if (m_After == null || !m_Before.SameAs(m_After))
                    ObjectChangeEvents.NoteProperties(m_Target);
            }
        }

        sealed class CreatedOperation : Operation
        {
            public Object Target;
            /// <summary>The GameObject made, or the one the component was added to, its ID and scene
            /// (an undo destroys the object).</summary>
            GameObject m_Owner;
            int m_OwnerId;
            int m_TargetId;
            GUID m_AssetGuid;
            Scene m_Scene;
            ObjectSnapshot m_Snapshot;
            /// <summary>Made by RegisterCreatedObjectUndo (not an added component).</summary>
            public bool Registered;

            /// <summary>A registered object is two entries of its name; unnamed, these two.</summary>
            public override void List(List<string> entries)
            {
                if (!Registered) base.List(entries);
                else if (string.IsNullOrEmpty(Name)) { entries.Add("Create Object"); entries.Add("Update Object"); }
                else { entries.Add(Name); entries.Add(Name); }
            }

            internal static CreatedOperation Of(Object target, string name)
            {
                var owner = target as GameObject ?? (target as Component)?.gameObject;
                return new CreatedOperation
                {
                    Target = target,
                    Name = name,
                    m_Owner = owner,
                    m_OwnerId = ObjectChangeEvents.Id(owner),
                    m_TargetId = ObjectChangeEvents.Id(target),
                    m_AssetGuid = owner == null ? ObjectChangeEvents.AssetGuid(target) : default,
                    m_Scene = ObjectChangeEvents.SceneOf(owner),
                };
            }

            public override void Undo()
            {
                if (Target != null)
                {
                    m_Snapshot = ObjectSnapshot.Capture(Target);
                    Object.DestroyImmediate(Target);
                }
            }

            public override void Redo()
            {
                if (m_Snapshot != null && Target == null)
                {
                    Target = m_Snapshot.Restore();
                    if (Target != null)
                    {
                        m_Owner = Target as GameObject ?? (Target as Component)?.gameObject;
                        m_OwnerId = ObjectChangeEvents.Id(m_Owner);
                        m_TargetId = ObjectChangeEvents.Id(Target);
                        m_Scene = ObjectChangeEvents.SceneOf(m_Owner);
                    }
                }
            }

            public override bool Concerns(Object o) => Target == o;

            public override void NoteChanges(bool undone)
            {
                if (!ObjectChangeEvents.Listening) return;
                if (m_Owner is null)
                {
                    if (Compat.EditorMenusEventsMeasured)
                    {
                        if (undone) ObjectChangeEvents.NoteDestroyedAsset(m_TargetId, m_AssetGuid);
                        else ObjectChangeEvents.NoteCreatedAsset(m_TargetId, m_AssetGuid);
                    }
                    else
                    {
                        Stubs.NotImplemented("ObjectChangeEvents for a created object that is neither a GameObject nor a component");
                    }
                }
                else if (Target is Component)
                    ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructure, new ChangeGameObjectStructureEventArgs(m_OwnerId, m_Scene));
                else if (undone)
                    ObjectChangeEvents.Note(ObjectChangeKind.DestroyGameObjectHierarchy, new DestroyGameObjectHierarchyEventArgs(m_OwnerId, 0, m_Scene));
                else
                    ObjectChangeEvents.Note(ObjectChangeKind.CreateGameObjectHierarchy, new CreateGameObjectHierarchyEventArgs(m_OwnerId, m_Scene));
            }
        }

        sealed class DestroyedOperation : Operation
        {
            public string Description;
            public Object Target;
            public ObjectSnapshot Snapshot;
            public int Id, ParentId, OwnerId;
            public Scene Scene;
            public GUID AssetGuid;

            /// <summary>Listed after a selection clear (measured for a GameObject that was not selected).</summary>
            public override void List(List<string> entries)
            {
                entries.Add("Clear Selection");
                base.List(entries);
            }

            /// <summary>A destroyed component changes its GameObject's structure (measured:
            /// tests/projects/scenesave prefab-writes removeRevert.event); a destroyed non-GameObject,
            /// non-Component object publishes DestroyAssetObject (tests/projects/editormenusevents).</summary>
            public override void NoteChanges(bool undone)
            {
                if (!ObjectChangeEvents.Listening) return;
                if (undone)
                {
                    if (Target is GameObject)
                        ObjectChangeEvents.Note(ObjectChangeKind.CreateGameObjectHierarchy, new CreateGameObjectHierarchyEventArgs(Id, Scene));
                    else if (OwnerId != 0)
                        ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructure, new ChangeGameObjectStructureEventArgs(OwnerId, Scene));
                    else if (Compat.EditorMenusEventsMeasured)
                        ObjectChangeEvents.NoteCreatedAsset(Id, AssetGuid);
                    return;
                }
                if (Target is GameObject)
                    ObjectChangeEvents.Note(ObjectChangeKind.DestroyGameObjectHierarchy, new DestroyGameObjectHierarchyEventArgs(Id, ParentId, Scene));
                else if (OwnerId != 0)
                    ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructure, new ChangeGameObjectStructureEventArgs(OwnerId, Scene));
                else if (Compat.EditorMenusEventsMeasured)
                    ObjectChangeEvents.NoteDestroyedAsset(Id, AssetGuid);
                else
                    Stubs.NotImplemented("ObjectChangeEvents for a destroyed object that is neither a GameObject nor a component");
            }

            public override void Undo()
            {
                if (Snapshot != null && Target == null)
                {
                    Target = Snapshot.Restore();
                    if (Target != null)
                    {
                        Id = ObjectChangeEvents.Id(Target);
                        if (Target is GameObject go)
                        {
                            ParentId = ObjectChangeEvents.ParentId(go.transform.parent);
                            Scene = ObjectChangeEvents.SceneOf(go);
                        }
                        else if (Target is Component comp)
                        {
                            OwnerId = ObjectChangeEvents.Id(comp.gameObject);
                            Scene = ObjectChangeEvents.SceneOf(comp);
                        }
                    }
                }
            }

            public override void Redo()
            {
                if (Target != null)
                {
                    Snapshot = ObjectSnapshot.Capture(Target);
                    Object.DestroyImmediate(Target);
                }
            }

            public override bool Concerns(Object o) => Target == o;
        }

        /// <summary>Full serializable snapshot of a GameObject hierarchy, Component, or standalone
        /// Object so Undo/Redo of <see cref="DestroyObjectImmediate"/> and
        /// <see cref="RegisterCreatedObjectUndo"/> can recreate objects faithfully.</summary>
        sealed class ObjectSnapshot
        {
            enum Kind { GameObject, Component, Standalone }

            readonly Kind m_Kind;
            readonly GameObjectSnapshot m_GameObject;
            readonly ComponentSnapshot m_Component;
            readonly StandaloneSnapshot m_Standalone;

            ObjectSnapshot(GameObjectSnapshot go) { m_Kind = Kind.GameObject; m_GameObject = go; }
            ObjectSnapshot(ComponentSnapshot comp) { m_Kind = Kind.Component; m_Component = comp; }
            ObjectSnapshot(StandaloneSnapshot obj) { m_Kind = Kind.Standalone; m_Standalone = obj; }

            internal static ObjectSnapshot Capture(Object target)
            {
                if (target == null) return null;
                if (target is GameObject go)
                    return new ObjectSnapshot(GameObjectSnapshot.Capture(go, captureParent: true));
                if (target is Component comp)
                    return new ObjectSnapshot(ComponentSnapshot.Capture(comp));
                return new ObjectSnapshot(StandaloneSnapshot.Capture(target));
            }

            internal Object Restore() => m_Kind switch
            {
                Kind.GameObject => m_GameObject?.Restore(parentOverride: null),
                Kind.Component => m_Component?.Restore(),
                Kind.Standalone => m_Standalone?.Restore(),
                _ => null,
            };

            static void TryRestoreInstanceId(Object obj, int originalId)
            {
                if (obj != null && originalId != 0 && ObjectRegistry.FindById(originalId) == null)
                    ObjectRegistry.ReassignId(obj, originalId);
            }

            sealed class GameObjectSnapshot
            {
                public string Name;
                public bool ActiveSelf;
                public int Layer;
                public string Tag;
                public HideFlags HideFlags;
                public bool IsStatic;
                public Scene Scene;
                public Transform Parent;
                public int ParentId;
                public int SiblingIndex;
                public int OriginalId;
                public int TransformOriginalId;
                public bool IsRectTransform;
                public ObjectState TransformState;
                public List<(Type Type, int OriginalId, ObjectState State)> Components;
                public List<GameObjectSnapshot> Children;

                internal static GameObjectSnapshot Capture(GameObject go, bool captureParent)
                {
                    var tr = go.transform;
                    var snap = new GameObjectSnapshot
                    {
                        Name = go.name,
                        ActiveSelf = go.activeSelf,
                        Layer = go.layer,
                        Tag = go.tag,
                        HideFlags = go.HideFlagsNoThrow,
                        IsStatic = go.isStatic,
                        Scene = go.scene,
                        Parent = captureParent ? tr.parent : null,
                        ParentId = captureParent && tr.parent != null ? tr.parent.GetInstanceID() : 0,
                        SiblingIndex = tr.GetSiblingIndex(),
                        OriginalId = go.GetInstanceID(),
                        TransformOriginalId = tr.GetInstanceID(),
                        IsRectTransform = tr is RectTransform,
                        TransformState = ObjectState.Capture(tr),
                        Components = new List<(Type, int, ObjectState)>(),
                        Children = new List<GameObjectSnapshot>(),
                    };
                    foreach (var comp in go.GetComponents<Component>())
                    {
                        if (comp == null || comp is Transform) continue;
                        snap.Components.Add((comp.GetType(), comp.GetInstanceID(), ObjectState.Capture(comp)));
                    }
                    int childCount = tr.childCount;
                    for (int i = 0; i < childCount; i++)
                    {
                        var child = tr.GetChild(i);
                        if (child != null && child.gameObject != null)
                            snap.Children.Add(Capture(child.gameObject, captureParent: false));
                    }
                    return snap;
                }

                internal GameObject Restore(Transform parentOverride)
                {
                    GameObject go = IsRectTransform
                        ? new GameObject(Name, typeof(RectTransform))
                        : new GameObject(Name);
                    // Deactivate before adding components or restoring state so Awake/OnEnable
                    // never fire on inactive objects or with default unrestored field values.
                    go.SetActive(false);
                    TryRestoreInstanceId(go, OriginalId);
                    TryRestoreInstanceId(go.transform, TransformOriginalId);

                    if (parentOverride != null)
                    {
                        go.transform.SetParent(parentOverride, false);
                    }
                    else
                    {
                        if (Scene.IsValid() && go.scene != Scene)
                            SceneManager.MoveGameObjectToScene(go, Scene);
                        var parent = Parent != null ? Parent : (ParentId != 0 ? ObjectRegistry.FindById(ParentId) as Transform : null);
                        if (parent != null)
                            go.transform.SetParent(parent, false);
                    }
                    go.layer = Layer;
                    if (!string.IsNullOrEmpty(Tag))
                    {
                        try { go.tag = Tag; } catch (Exception) { }
                    }
                    go.hideFlags = HideFlags;
                    go.isStatic = IsStatic;
                    TransformState?.Restore(go.transform);

                    var matched = new HashSet<Component>(ReferenceEqualityComparer.Instance) { go.transform };
                    foreach (var (type, compId, state) in Components)
                    {
                        try
                        {
                            // Reuse an unmatched component auto-added by an earlier component's
                            // [RequireComponent] attribute instead of duplicating or failing on
                            // [DisallowMultipleComponent].
                            Component comp = null;
                            foreach (var existing in go.GetComponents(type))
                            {
                                if (existing != null && existing.GetType() == type && !matched.Contains(existing))
                                {
                                    comp = existing;
                                    break;
                                }
                            }
                            comp ??= go.AddComponent(type);
                            if (comp != null)
                            {
                                matched.Add(comp);
                                TryRestoreInstanceId(comp, compId);
                                state?.Restore(comp);
                            }
                        }
                        catch (Exception e)
                        {
                            Debug.LogException(e);
                        }
                    }

                    for (int i = 0; i < Children.Count; i++)
                        Children[i].Restore(go.transform);

                    if (SiblingIndex >= 0)
                        go.transform.SetSiblingIndex(SiblingIndex);
                    go.SetActive(ActiveSelf);

                    if (go.scene.Data is SceneData sceneData)
                        SceneManagement.EditorSceneManager.Dirty(sceneData);
                    return go;
                }
            }

            sealed class ComponentSnapshot
            {
                public GameObject Owner;
                public int OwnerId;
                public Type ComponentType;
                public int OriginalId;
                public ObjectState State;

                internal static ComponentSnapshot Capture(Component comp) => new ComponentSnapshot
                {
                    Owner = comp.gameObject,
                    OwnerId = comp.gameObject != null ? comp.gameObject.GetInstanceID() : 0,
                    ComponentType = comp.GetType(),
                    OriginalId = comp.GetInstanceID(),
                    State = ObjectState.Capture(comp),
                };

                internal Component Restore()
                {
                    var owner = Owner != null ? Owner : (OwnerId != 0 ? ObjectRegistry.FindById(OwnerId) as GameObject : null);
                    if (owner == null || ComponentType == null) return null;
                    var comp = owner.AddComponent(ComponentType);
                    if (comp == null) return null;
                    TryRestoreInstanceId(comp, OriginalId);
                    State?.Restore(comp);
                    if (owner.scene.Data is SceneData sceneData)
                        SceneManagement.EditorSceneManager.Dirty(sceneData);
                    return comp;
                }
            }

            sealed class StandaloneSnapshot
            {
                public Type ObjectType;
                public string Name;
                public HideFlags HideFlags;
                public int OriginalId;
                public Shader MaterialShader;
                public ObjectState State;

                internal static StandaloneSnapshot Capture(Object obj) => new StandaloneSnapshot
                {
                    ObjectType = obj.GetType(),
                    Name = obj.name,
                    HideFlags = obj.HideFlagsNoThrow,
                    OriginalId = obj.GetInstanceID(),
                    MaterialShader = obj is Material mat ? mat.shader : null,
                    State = ObjectState.Capture(obj),
                };

                internal Object Restore()
                {
                    if (ObjectType == null) return null;
                    Object restored = null;
                    if (typeof(ScriptableObject).IsAssignableFrom(ObjectType))
                        restored = ScriptableObject.CreateInstance(ObjectType);
                    else if (ObjectType == typeof(Material))
                        restored = MaterialShader != null ? new Material(MaterialShader) : new Material();
                    else
                    {
                        try { restored = (Object)Activator.CreateInstance(ObjectType, nonPublic: true); }
                        catch (Exception) { return null; }
                    }
                    if (restored == null) return null;
                    TryRestoreInstanceId(restored, OriginalId);
                    restored.name = Name;
                    restored.hideFlags = HideFlags;
                    State?.Restore(restored);
                    return restored;
                }
            }
        }

        sealed class MoveSceneOperation : Operation
        {
            public GameObject Target;
            public Scene BeforeScene, AfterScene;
            public int BeforeParentId, AfterParentId;

            public override void NoteChanges(bool undone)
            {
                if (!ObjectChangeEvents.Listening || Target == null) return;
                var (fromScene, fromParent, toScene, toParent) = undone
                    ? (AfterScene, AfterParentId, BeforeScene, BeforeParentId)
                    : (BeforeScene, BeforeParentId, AfterScene, AfterParentId);
                ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectParent, new ChangeGameObjectParentEventArgs(
                    ObjectChangeEvents.Id(Target), fromScene, fromParent, toScene, toParent));
            }

            public override void Undo()
            {
                if (Target != null && BeforeScene.IsValid())
                    SceneManager.MoveGameObjectToScene(Target, BeforeScene);
            }

            public override void Redo()
            {
                if (Target != null && AfterScene.IsValid())
                    SceneManager.MoveGameObjectToScene(Target, AfterScene);
            }

            public override bool Concerns(Object o) => Target == o;
        }

        sealed class ParentOperation : Operation
        {
            public Transform Target, Before, After;
            public StateOperation State;
            public Scene BeforeScene;

            public override void NoteChanges(bool undone)
            {
                if (!ObjectChangeEvents.Listening || Target == null) return;
                var (from, to) = undone ? (After, Before) : (Before, After);
                var scene = Target.gameObject.scene;
                ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectParent, new ChangeGameObjectParentEventArgs(
                    ObjectChangeEvents.Id(Target.gameObject), undone ? scene : BeforeScene, ObjectChangeEvents.ParentId(from), scene, ObjectChangeEvents.ParentId(to)));
            }

            public override void Undo()
            {
                if (Target == null) return;
                using (EditorUtility.SuppressSetterDirtyScope.Begin()) Target.SetParent(Before, false);
                State.Undo();
            }

            public override void Redo()
            {
                if (Target == null) return;
                using (EditorUtility.SuppressSetterDirtyScope.Begin()) Target.SetParent(After, false);
                State.Redo();
            }

            public override bool Concerns(Object o) => Target == o;
        }

        sealed class SiblingIndexOperation : Operation
        {
            public Transform Target;
            public int Before, After;

            public override void NoteChanges(bool undone)
            {
                if (!ObjectChangeEvents.Listening || Target == null) return;
                var scene = Target.gameObject.scene;
                if (Target.parent != null)
                    ObjectChangeEvents.Note(ObjectChangeKind.ChangeChildrenOrder,
                        new ChangeChildrenOrderEventArgs(ObjectChangeEvents.ParentId(Target.parent), scene));
                else
                    ObjectChangeEvents.Note(ObjectChangeKind.ChangeRootOrder,
                        new ChangeRootOrderEventArgs(ObjectChangeEvents.Id(Target.gameObject), scene));
            }

            public override void Undo()
            {
                if (Target != null) Target.SetSiblingIndex(Before);
            }

            public override void Redo()
            {
                if (Target != null) Target.SetSiblingIndex(After);
            }

            public override bool Concerns(Object o) => Target == o;
        }

        sealed class SelectionOperation : Operation
        {
            public int[] Before, After;
            public int BeforeActive, AfterActive;
            public int BeforeContext, AfterContext;
            public DataMode BeforeDataMode, AfterDataMode;

            public override void Undo()
            {
                Selection.Restore(Before, BeforeActive, BeforeContext, BeforeDataMode);
                OnSelectionUndo(redo: false);
            }

            public override void Redo()
            {
                Selection.Restore(After, AfterActive, AfterContext, AfterDataMode);
                OnSelectionUndo(redo: true);
            }
        }
    }

    public partial struct UndoRedoInfo
    {
        public string undoName;
        public int undoGroup;
        int m_IsRedo;

        public bool isRedo
        {
            get => m_IsRedo != 0;
            set => m_IsRedo = value ? 1 : 0;
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>An object's serialized state: its script fields (as JsonUtility writes them,
    /// references by instance) and the native properties Unbound models.</summary>
    internal sealed class ObjectState
    {
        string m_Json;
        Material.UndoSnapshot m_Material;
        UnityEngine.Tilemaps.Tilemap.UndoSnapshot m_Tilemap;
        readonly List<(SerializedTree.NativeField Field, object Value)> m_Native = new List<(SerializedTree.NativeField, object)>();

        internal static ObjectState Capture(Object target)
        {
            var state = new ObjectState();
            foreach (var field in SerializedTree.NativeFields(target))
            {
                if (field.ReadOnly || field.Set == null) continue;
                try { state.m_Native.Add((field, SerializedTree.CopyLeaf(field.Get(target), field.Shape))); }
                catch (Exception) { }
            }
            if (SerializedTree.IsScript(target)) state.m_Json = JsonUtility.ToJson(target);
            if (Compat.EditorMaterialEditorMeasured && target is Material mat) state.m_Material = mat.CaptureUndoSnapshot();
            if (target is UnityEngine.Tilemaps.Tilemap tm) state.m_Tilemap = tm.CaptureUndoSnapshot();
            return state;
        }

        /// <summary>Whether two captures of an object hold the same state.</summary>
        internal bool SameAs(ObjectState other)
        {
            if (other == null || m_Json != other.m_Json || m_Native.Count != other.m_Native.Count) return false;
            if ((m_Material != null) != (other.m_Material != null) || (m_Material != null && !m_Material.SameAs(other.m_Material))) return false;
            if ((m_Tilemap != null) != (other.m_Tilemap != null) || (m_Tilemap != null && !m_Tilemap.SameAs(other.m_Tilemap))) return false;
            for (int i = 0; i < m_Native.Count; i++)
            {
                object a = m_Native[i].Value, b = other.m_Native[i].Value;
                if (Equals(a, b)) continue;
                if (a is System.Collections.IEnumerable x && b is System.Collections.IEnumerable y && !(a is string)
                    && System.Linq.Enumerable.SequenceEqual(System.Linq.Enumerable.Cast<object>(x), System.Linq.Enumerable.Cast<object>(y))) continue;
                return false;
            }
            return true;
        }

        internal void Restore(Object target)
        {
            Unbound.Runtime.PrefabRecords.Drop(target);
            using (UnityEditor.EditorUtility.SuppressSetterDirtyScope.Begin())
            {
                foreach (var (field, value) in m_Native)
                {
                    try { field.Set(target, SerializedTree.CopyLeaf(value, field.Shape)); }
                    catch (Exception e) { Debug.LogException(e); }
                }
            }
            if (m_Json != null) JsonUtility.FromJsonOverwrite(m_Json, target);
            if (m_Material != null && target is Material mat) mat.RestoreUndoSnapshot(m_Material);
            if (m_Tilemap != null && target is UnityEngine.Tilemaps.Tilemap tm) tm.RestoreUndoSnapshot(m_Tilemap);
        }
    }
}
