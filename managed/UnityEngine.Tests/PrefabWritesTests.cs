using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    public class PrefabTestHolder : MonoBehaviour
    {
        public int count = 3;
        public string label = "plain";
        public List<string> words = new List<string>();
        public int[] layers = new[] { 10, 20, 30 };
        public Transform link;
    }

    public class PrefabHexArrayHolder : MonoBehaviour
    {
        public int[] layers = new[] { -77406459 };
    }

    public class PrefabValidateSpy : MonoBehaviour
    {
        public int validateCount;
        void OnValidate() => validateCount++;
    }

    [ExecuteAlways]
    public class PrefabMergeLifecycleSpy : MonoBehaviour
    {
        public static readonly List<int> AwakeGameObjectIds = new List<int>();
        [NonSerialized] internal int enableCount;
        [NonSerialized] internal int disableCount;
        void Awake() => AwakeGameObjectIds.Add(gameObject.GetInstanceID());
        void OnEnable() => enableCount++;
        void OnDisable() => disableCount++;
    }

    /// <summary>
    /// Prefab writes as the Unity 6000.0.71f1 Editor does them (tests/projects/scenesave
    /// prefab-writes, prefab-api): overrides applied to the prefab's file and merged into every
    /// loaded instance, each keeping its own overrides; reverts; SetPropertyModifications; a
    /// component added to an instance applied; a prefab asset changed by script saved; and
    /// ReloadScene's argument checks.
    /// </summary>
    [Collection("Frames")]
    public class PrefabWritesTests : IDisposable
    {
        // Prefab writes are measured for 6000.0 only (other families refuse them): the whole class,
        // its setup's prefab save included, runs as that release.
        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly string m_Project = Path.Combine(Path.GetTempPath(), "unbound-prefab-writes-" + Guid.NewGuid().ToString("N"));
        readonly string m_PreviousProject = ProjectInfo.ProjectPath;
        readonly string m_Guid = Guid.NewGuid().ToString("N");
        readonly List<Object> m_Made = new List<Object>();
        readonly LoadedFile m_File;
        readonly GameObject m_Asset;
        readonly GameObject m_AssetPart;

        const string AssetPath = "Assets/Thing.prefab";

        public PrefabWritesTests()
        {
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets"));
            ProjectInfo.ProjectPath = m_Project;
            m_File = new LoadedFile { Path = AssetPath, Guid = m_Guid };
            using (ObjectRegistry.AsAssets())
            {
                m_Asset = AssetObject("Thing", null, 100);
                m_AssetPart = AssetObject("Part", m_Asset.transform, 200);
                var holder = (PrefabTestHolder)AssetComponent(m_Asset, typeof(PrefabTestHolder), 102);
                holder.link = m_AssetPart.transform;
                AssetComponent(m_AssetPart, typeof(BoxCollider), 202);
            }
            m_AssetPart.transform.m_LocalPosition = new Vector3(0f, 1f, 0f);
            m_File.MainObject = m_Asset;
            m_File.Roots.Add(m_Asset);
            AssetDatabaseRuntime.AddLoaded(m_File);
            Assert.True(PrefabAssets.Save(m_File));
        }

        GameObject AssetObject(string name, Transform parent, long id)
        {
            var go = new GameObject(name, bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
            var t = (Transform)ComponentFactory.Create(typeof(Transform), go, deserializing: true);
            t.IsPersistentAsset = true;
            go.m_Transform = t;
            go.m_Components.Add(t);
            if (parent != null)
            {
                t.m_Parent = parent;
                parent.m_Children.Add(t);
            }
            m_File.Objects[id] = go;
            m_File.Objects[id + 1] = t;
            m_Made.Add(go);
            return go;
        }

        Component AssetComponent(GameObject go, Type type, long id)
        {
            var c = ComponentFactory.Create(type, go, deserializing: true);
            c.IsPersistentAsset = true;
            go.m_Components.Add(c);
            m_File.Objects[id] = c;
            return c;
        }

        public void Dispose()
        {
            foreach (var o in m_Made) if (o != null) Object.DestroyImmediate(o, true);
            AssetDatabaseRuntime.Invalidate(m_Guid);
            foreach (var f in m_Dependents) AssetDatabaseRuntime.Invalidate(f.Guid);
            ProjectInfo.ProjectPath = m_PreviousProject;
            try { Directory.Delete(m_Project, true); } catch (IOException) { }
            m_Release.Dispose();
        }

        GameObject Instance()
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(m_Asset);
            m_Made.Add(go);
            return go;
        }

        string FileText() => File.ReadAllText(Path.Combine(m_Project, AssetPath));

        static string PositionX(GameObject instance) =>
            Array.Find(PrefabUtility.GetPropertyModifications(instance), m => m.propertyPath == "m_LocalPosition.x" && m.target is Transform)?.value;

        /// <summary>GetPropertyModifications in Edit mode answers a Transform's change once an update
        /// has passed (its pose at the last update until then), and at once after a record, a later
        /// change in the same update answering the recorded pose (tests/projects/scenesave
        /// modification-timing; record-then-change follows the Scripting API's "record those changes").</summary>
        [Fact]
        public void ModificationsTakeATransformsChangeAtTheNextUpdateOrARecord()
        {
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            try { TakeAtTheNextUpdateOrARecord(); }
            finally { EditorSession.IsPlaying = playing; }
        }

        /// <summary>An Undo flush of several objects of one instance, and an apply of a SerializedObject
        /// over several of them, record the instance once (one walk of its objects, not one per object).</summary>
        [Fact]
        public void AFlushAndAnApplyRecordEachInstanceOnce()
        {
            var instance = Instance();
            var root = instance.transform;
            var part = instance.transform.Find("Part");
            var targets = new Object[] { root, part, instance, part.gameObject };
            Undo.RecordObjects(targets, "Move");
            root.localPosition = new Vector3(1f, 0f, 0f);
            part.localPosition = new Vector3(0f, 1f, 0f);
            int before = PrefabInstances.Walks;
            Undo.FlushUndoRecordObjects();
            Assert.Equal(before + 1, PrefabInstances.Walks);

            var so = new SerializedObject(new Object[] { root, part });
            so.FindProperty("m_LocalPosition.z").floatValue = 2f;
            before = PrefabInstances.Walks;
            so.ApplyModifiedPropertiesWithoutUndo();
            Assert.Equal(before + 1, PrefabInstances.Walks);
        }

        void TakeAtTheNextUpdateOrARecord()
        {
            var instance = Instance();
            var t = instance.transform;
            PrefabRecordTiming.FrameBoundary();
            t.localPosition = new Vector3(4f, 0f, 0f);
            Assert.Equal("0", PositionX(instance));
            PrefabRecordTiming.FrameBoundary();
            Assert.Equal("4", PositionX(instance));
            t.localPosition = new Vector3(5f, 0f, 0f);
            Assert.Equal("4", PositionX(instance));
            PrefabRecordTiming.FrameBoundary();
            Assert.Equal("5", PositionX(instance));

            t.localPosition = new Vector3(6f, 0f, 0f);
            PrefabUtility.RecordPrefabInstancePropertyModifications(t);
            Assert.Equal("6", PositionX(instance));
            t.localPosition = new Vector3(7f, 0f, 0f);
            Assert.Equal("6", PositionX(instance));
            PrefabRecordTiming.FrameBoundary();
            Assert.Equal("7", PositionX(instance));
        }

        [Fact]
        public void ValuesAreSetByTheirPropertyPaths()
        {
            var go = new GameObject("paths");
            m_Made.Add(go);
            var holder = go.AddComponent<PrefabTestHolder>();
            var refs = new ValueReferences();
            PrefabValues.Write(go.transform, new[] { ("m_LocalPosition.y", YText.Scalar("2")) }, refs);
            PrefabValues.Write(holder, new[]
            {
                ("words.Array.size", YText.Scalar("2")),
                ("words.Array.data[1]", YText.Scalar("b")),
                ("count", YText.Scalar("9")),
                ("missing.path", YText.Scalar("1")),
            }, refs);
            Assert.Equal(2f, go.transform.localPosition.y);
            Assert.Equal(9, holder.count);
            Assert.Equal(2, holder.words.Count);
            Assert.Equal("b", holder.words[1]);
            // A disabled state goes through the setter.
            PrefabValues.Write(holder, new[] { ("m_Enabled", YText.Scalar("0")) }, refs);
            Assert.False(holder.enabled);
        }

        [Fact]
        public void ValuesFlattenAndSetPrimitiveHexArraysByPropertyPath()
        {
            var go = new GameObject("hex-paths");
            m_Made.Add(go);
            var holder = go.AddComponent<PrefabHexArrayHolder>();
            var refs = new ValueReferences();
            var flat = PrefabValues.ByPath(PrefabValues.Flatten(PrefabValues.Fields(holder, null, refs)));
            Assert.Equal("1", flat["layers.Array.size"].Text);
            Assert.Equal("-77406459", flat["layers.Array.data[0]"].Text);
            PrefabValues.Write(holder, new[]
            {
                ("layers.Array.size", YText.Scalar("2")),
                ("layers.Array.data[1]", YText.Scalar("456875869")),
            }, refs);
            Assert.Equal(new[] { -77406459, 456875869 }, holder.layers);

            // Stale out-of-bounds Array.data[i] is ignored; data[i] before Array.size lands in the
            // resized array, and unoverridden newly grown slots default to 0.
            PrefabValues.Write(holder, new[]
            {
                ("layers.Array.size", YText.Scalar("2")),
                ("layers.Array.data[2]", YText.Scalar("999")),
                ("layers.Array.data[5]", YText.Scalar("888")),
            }, refs);
            Assert.Equal(new[] { -77406459, 456875869 }, holder.layers);

            PrefabValues.Write(holder, new[]
            {
                ("layers.Array.data[2]", YText.Scalar("30")),
                ("layers.Array.size", YText.Scalar("4")),
            }, refs);
            Assert.Equal(new[] { -77406459, 456875869, 30, 0 }, holder.layers);

            // Trailing segments after Array.size are ignored and do not resize the array.
            PrefabValues.Write(holder, new[]
            {
                ("layers.Array.size.extra", YText.Scalar("1")),
            }, refs);
            Assert.Equal(new[] { -77406459, 456875869, 30, 0 }, holder.layers);
        }

        [Serializable]
        struct PrefabCompositeSlot
        {
            public string title;
            public Vector3[] points;
        }

        sealed class PrefabCompositeArrayHolder : MonoBehaviour
        {
            public PrefabCompositeSlot[] groups = new[]
            {
                new PrefabCompositeSlot { title = "g0", points = new[] { new Vector3(1f, 2f, 3f) } },
            };
        }

        [Fact]
        public void PrefabValuesWriteInitializesUnoverriddenGrownCompositeSlotsWithNonNullDefaults()
        {
            var go = new GameObject("composite-growth");
            m_Made.Add(go);
            var holder = go.AddComponent<PrefabCompositeArrayHolder>();
            var refs = new ValueReferences();
            PrefabValues.Write(holder, new[]
            {
                ("groups.Array.size", YText.Scalar("2")),
            }, refs);
            Assert.Equal(2, holder.groups.Length);
            Assert.Equal("g0", holder.groups[0].title);
            Assert.Equal("", holder.groups[1].title);
            Assert.NotNull(holder.groups[1].points);
            Assert.Empty(holder.groups[1].points);
        }

        [Fact]
        public void AnInstancesChangedEngineValuesAreModificationsInTargetOrder()
        {
            var instance = Instance();
            var part = instance.transform.Find("Part");
            part.GetComponent<BoxCollider>().size = new Vector3(2f, 1f, 1f);
            part.localPosition = new Vector3(0f, 3f, 0f);
            var mods = PrefabUtility.GetPropertyModifications(instance);
            var paths = Array.ConvertAll(mods, m => m.propertyPath);
            // The root's pose and name first (targets 101 and 100 order: 100 < 101), then Part's.
            Assert.Equal("m_Name", paths[0]);
            Assert.Contains("m_LocalPosition.y", paths);
            Assert.Contains("m_Size.x", paths);
            Assert.True(Array.IndexOf(paths, "m_Size.x") > Array.LastIndexOf(paths, "m_LocalEulerAnglesHint.z"));
            // A script's change is one once recorded.
            var holder = instance.GetComponent<PrefabTestHolder>();
            holder.count = 8;
            Assert.DoesNotContain("count", Array.ConvertAll(PrefabUtility.GetPropertyModifications(instance), m => m.propertyPath));
            PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
            Assert.Contains("count", Array.ConvertAll(PrefabUtility.GetPropertyModifications(instance), m => m.propertyPath));
        }

        /// <summary>In Play mode a recorded script's overrides are those of its last record: a
        /// property changed since is listed once recorded again (tests/projects/animatorapi
        /// modify.overridden.*).</summary>
        [Fact]
        public void ARecordedScriptListsALaterChangeOnceRecordedAgain()
        {
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = true;
            try
            {
                var instance = Instance();
                var holder = instance.GetComponent<PrefabTestHolder>();
                string[] Paths() => Array.ConvertAll(PrefabUtility.GetPropertyModifications(instance), m => m.propertyPath);
                holder.count = 8;
                PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
                Assert.Contains("count", Paths());
                holder.label = "later";
                Assert.DoesNotContain("label", Paths());
                PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
                Assert.Contains("label", Paths());
            }
            finally
            {
                EditorSession.IsPlaying = playing;
            }
        }

        static string ValueOf(GameObject instance, string path)
        {
            foreach (var m in PrefabUtility.GetPropertyModifications(instance))
                if (m.propertyPath == path) return m.value;
            return null;
        }

        /// <summary>A stored modification set back to the prefab's value and recorded lists the
        /// recorded value, as before records were kept.</summary>
        [Fact]
        public void AStoredModificationTakesTheRecordedValue()
        {
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = true;
            try
            {
                var instance = Instance();
                var holder = instance.GetComponent<PrefabTestHolder>();
                // A stored modification (as an instance read from a scene file has).
                PrefabUtility.SetPropertyModifications(instance, new[]
                {
                    new PropertyModification { target = m_Asset.GetComponent<PrefabTestHolder>(), propertyPath = "count", value = "5" },
                });
                Assert.Equal("5", ValueOf(instance, "count"));
                holder.count = 3;
                PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
                Assert.Equal("3", ValueOf(instance, "count"));
            }
            finally
            {
                EditorSession.IsPlaying = playing;
            }
        }

        /// <summary>An engine write to a recorded script (a revert, set modifications, an Undo)
        /// drops the values its record kept: a removed override is not listed from the record.</summary>
        [Fact]
        public void AnEngineWriteDropsARecordsValues()
        {
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = true;
            try
            {
                var instance = Instance();
                var holder = instance.GetComponent<PrefabTestHolder>();
                holder.count = 8;
                PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
                Assert.Equal("8", ValueOf(instance, "count"));
                PrefabUtility.RevertPropertyOverride(new SerializedObject(holder).FindProperty("count"), InteractionMode.AutomatedAction);
                Assert.Equal(3, holder.count);
                Assert.Null(ValueOf(instance, "count"));
                holder.count = 9;
                PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
                Assert.Equal("9", ValueOf(instance, "count"));

                PrefabUtility.SetPropertyModifications(instance, new PropertyModification[0]);
                Assert.Equal(3, holder.count);
                Assert.Null(ValueOf(instance, "count"));

                Undo.RecordObject(holder, "count");
                holder.count = 7;
                PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
                Assert.Equal("7", ValueOf(instance, "count"));
                Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                Assert.Equal(3, holder.count);
                Assert.Null(ValueOf(instance, "count"));
            }
            finally
            {
                EditorSession.IsPlaying = playing;
            }
        }

        [Fact]
        public void SerializedPropertyPrefabOverrideSetterRevertsAndRecordsOverrides()
        {
            var instance = Instance();
            var holder = instance.GetComponent<PrefabTestHolder>();
            holder.count = 11;
            var so = new SerializedObject(holder);
            var prop = so.FindProperty("count");

            // Setting prefabOverride = true records the modified instance value as an override.
            prop.prefabOverride = true;
            Assert.True(prop.prefabOverride);
            Assert.Equal("11", ValueOf(instance, "count"));

            // Setting prefabOverride = false reverts the override back to the prefab asset value (3).
            prop.prefabOverride = false;
            Assert.False(prop.prefabOverride);
            Assert.Equal(3, holder.count);
            Assert.Equal(3, prop.intValue);
            Assert.Null(ValueOf(instance, "count"));
        }

        [Fact]
        public void AnAppliedPropertyIsWrittenAndEveryInstanceTakesItButForItsOwnOverride()
        {
            var first = Instance();
            var second = Instance();
            var third = Instance();
            var updated = new List<GameObject>();
            PrefabUtility.PrefabInstanceUpdated callback = go => updated.Add(go);
            PrefabUtility.prefabInstanceUpdated += callback;
            try
            {
                var holder = first.GetComponent<PrefabTestHolder>();
                holder.count = 40;
                holder.label = "first label";
                PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
                // The second overrides the count itself; the third has no override.
                var other = second.GetComponent<PrefabTestHolder>();
                other.count = 7;
                PrefabUtility.RecordPrefabInstancePropertyModifications(other);
                PrefabUtility.ApplyPropertyOverride(new SerializedObject(holder).FindProperty("count"), AssetPath, InteractionMode.AutomatedAction);
                Assert.Equal(40, m_Asset.GetComponent<PrefabTestHolder>().count);
                Assert.Equal("plain", m_Asset.GetComponent<PrefabTestHolder>().label);
                Assert.Contains("count: 40", FileText());
                Assert.Equal(40, holder.count);
                Assert.Equal("first label", holder.label);
                Assert.Equal(7, other.count);
                Assert.Equal(40, third.GetComponent<PrefabTestHolder>().count);
                Assert.Equal(new[] { first, second, third }, updated);
                var paths = Array.ConvertAll(PrefabUtility.GetPropertyModifications(first), m => m.propertyPath);
                Assert.DoesNotContain("count", paths);
                Assert.Contains("label", paths);
                // A reference inside the instance is the prefab's own object in the asset.
                Assert.Same(m_AssetPart.transform, m_Asset.GetComponent<PrefabTestHolder>().link);
                Assert.Same(third.transform.Find("Part"), third.GetComponent<PrefabTestHolder>().link);
            }
            finally { PrefabUtility.prefabInstanceUpdated -= callback; }
        }

        [Fact]
        public void ARevertedInstanceKeepsItsRootsPoseAndName()
        {
            var instance = Instance();
            instance.transform.localPosition = new Vector3(8f, 0f, 0f);
            var part = instance.transform.Find("Part");
            part.localScale = new Vector3(2f, 2f, 2f);
            var holder = instance.GetComponent<PrefabTestHolder>();
            holder.count = 55;
            PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
            PrefabUtility.RevertObjectOverride(part, InteractionMode.AutomatedAction);
            Assert.Equal(Vector3.one, part.localScale);
            Assert.Equal(55, holder.count);
            PrefabUtility.RevertPrefabInstance(instance, InteractionMode.AutomatedAction);
            Assert.Equal(3, holder.count);
            Assert.Equal(new Vector3(8f, 0f, 0f), instance.transform.localPosition);
            Assert.Equal("Thing", instance.name);
            // The prefab is not written by a revert.
            Assert.Contains("count: 3", FileText());
        }

        [Fact]
        public void SetModificationsReplaceTheInstancesOverrides()
        {
            var instance = Instance();
            var holder = instance.GetComponent<PrefabTestHolder>();
            holder.label = "unrecorded";
            var assetHolder = m_Asset.GetComponent<PrefabTestHolder>();
            var mods = new List<PropertyModification>(PrefabUtility.GetPropertyModifications(instance))
            {
                new PropertyModification { target = assetHolder, propertyPath = "count", value = "21" },
                new PropertyModification { target = assetHolder, propertyPath = "link", objectReference = instance.transform },
            };
            PrefabUtility.SetPropertyModifications(instance, mods.ToArray());
            Assert.Equal(21, holder.count);
            Assert.Same(instance.transform, holder.link);
            Assert.Equal("plain", holder.label);
            var stored = PrefabUtility.GetPropertyModifications(instance);
            int count = Array.FindIndex(stored, m => m.propertyPath == "count");
            int name = Array.FindIndex(stored, m => m.propertyPath == "m_Name");
            // Ordered by target: the GameObject (100), its Transform (101), the script (102).
            Assert.True(name < count);
            Assert.Equal("21", stored[count].value);
        }

        [Fact]
        public void AnAppliedAddedComponentIsThePrefabsAndTheInstancesLink()
        {
            var instance = Instance();
            var part = instance.transform.Find("Part").gameObject;
            var sphere = part.AddComponent<SphereCollider>();
            sphere.radius = 3f;
            Assert.True(PrefabUtility.IsAddedComponentOverride(sphere));
            Assert.Single(PrefabUtility.GetAddedComponents(instance));
            PrefabUtility.ApplyAddedComponent(sphere, AssetPath, InteractionMode.AutomatedAction);
            var assetSphere = m_AssetPart.GetComponent<SphereCollider>();
            Assert.NotNull(assetSphere);
            Assert.Equal(3f, assetSphere.radius);
            Assert.True(PrefabUtility.IsPartOfPrefabInstance(sphere));
            Assert.Same(assetSphere, PrefabUtility.GetCorrespondingObjectFromSource(sphere));
            Assert.Contains("m_Radius: 3", FileText());
            Assert.Empty(PrefabUtility.GetAddedComponents(instance));
            // Another instance gets the prefab's new component.
            var other = Instance();
            Assert.NotNull(other.transform.Find("Part").GetComponent<SphereCollider>());
        }

        [Fact]
        public void ARemovedComponentIsListedAndComesBackWhenReverted()
        {
            var instance = Instance();
            var part = instance.transform.Find("Part").gameObject;
            Object.DestroyImmediate(part.GetComponent<BoxCollider>());
            var removed = PrefabUtility.GetRemovedComponents(instance);
            Assert.Single(removed);
            Assert.Same(m_AssetPart.GetComponent<BoxCollider>(), removed[0].assetComponent);
            PrefabUtility.RevertRemovedComponent(part, removed[0].assetComponent, InteractionMode.AutomatedAction);
            Assert.NotNull(part.GetComponent<BoxCollider>());
            Assert.Empty(PrefabUtility.GetRemovedComponents(instance));
        }

        [Fact]
        public void ASavedPrefabAssetsScriptChangeReachesInstancesThatDoNotOverrideIt()
        {
            var plain = Instance();
            var overriding = Instance();
            var own = overriding.GetComponent<PrefabTestHolder>();
            own.label = "own";
            PrefabUtility.RecordPrefabInstancePropertyModifications(own);
            m_Asset.GetComponent<PrefabTestHolder>().label = "from asset";
            PrefabUtility.SavePrefabAsset(m_Asset, out var saved);
            Assert.True(saved);
            Assert.Equal("from asset", plain.GetComponent<PrefabTestHolder>().label);
            Assert.Equal("own", own.label);
            Assert.Contains("label: from asset", FileText());
            Assert.Throws<ArgumentException>(() => PrefabUtility.SavePrefabAsset(m_AssetPart));
        }

        [Fact]
        public void ASavedPrefabAssetsHexArrayChangeReachesUnmodifiedInstancesAndPreservesShrunkOverrides()
        {
            var plain = Instance();
            var shrunk = Instance();
            var shrunkHolder = shrunk.GetComponent<PrefabTestHolder>();
            shrunkHolder.layers = new[] { 10 };
            PrefabUtility.RecordPrefabInstancePropertyModifications(shrunkHolder);

            var shrunkEdited = Instance();
            var shrunkEditedHolder = shrunkEdited.GetComponent<PrefabTestHolder>();
            shrunkEditedHolder.layers = new[] { 77 };
            PrefabUtility.RecordPrefabInstancePropertyModifications(shrunkEditedHolder);

            var empty = Instance();
            var emptyHolder = empty.GetComponent<PrefabTestHolder>();
            emptyHolder.layers = Array.Empty<int>();
            PrefabUtility.RecordPrefabInstancePropertyModifications(emptyHolder);

            // 1. In-place edit on the prefab asset propagates to unmodified instance, updates
            //    unoverridden element [0] on the size-only shrunk instance without re-expanding it,
            //    and preserves both element and size overrides on shrunkEdited and empty.
            var assetHolder = m_Asset.GetComponent<PrefabTestHolder>();
            assetHolder.layers = new[] { 99, 20, 30 };
            assetHolder.label = "merged";
            PrefabUtility.SavePrefabAsset(m_Asset, out var saved);
            Assert.True(saved);
            Assert.Equal(new[] { 99, 20, 30 }, plain.GetComponent<PrefabTestHolder>().layers);
            Assert.Equal("merged", plain.GetComponent<PrefabTestHolder>().label);
            Assert.Equal(new[] { 99 }, shrunkHolder.layers);
            Assert.Equal("merged", shrunkHolder.label);
            Assert.Equal(new[] { 77 }, shrunkEditedHolder.layers);
            Assert.Equal("merged", shrunkEditedHolder.label);
            Assert.Empty(emptyHolder.layers);
            Assert.Equal("merged", emptyHolder.label);

            // 2. Growing and shrinking the prefab asset's packed-hex array also propagates cleanly.
            assetHolder.layers = new[] { 99, 20, 30, 40 };
            PrefabUtility.SavePrefabAsset(m_Asset, out saved);
            Assert.True(saved);
            Assert.Equal(new[] { 99, 20, 30, 40 }, plain.GetComponent<PrefabTestHolder>().layers);
            Assert.Equal(new[] { 99 }, shrunkHolder.layers);
            Assert.Equal(new[] { 77 }, shrunkEditedHolder.layers);

            assetHolder.layers = new[] { 5, 6 };
            PrefabUtility.SavePrefabAsset(m_Asset, out saved);
            Assert.True(saved);
            Assert.Equal(new[] { 5, 6 }, plain.GetComponent<PrefabTestHolder>().layers);
            Assert.Equal(new[] { 5 }, shrunkHolder.layers);
            Assert.Equal(new[] { 77 }, shrunkEditedHolder.layers);
        }

        /// <summary>A dirty prefab asset is written by SaveAssetIfDirty of any of its objects and
        /// by SaveAssets, and is then no longer dirty; the Editor's exit save leaves it dirty and
        /// unwritten; a script's field set alone writes nothing (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/scenesave prefab-dirty-saves single.*, fields.*, exit.*,
        /// unmarked.*).</summary>
        [Fact]
        public void ADirtyPrefabAssetIsWrittenBySavesAndNotAtExit()
        {
            var holder = m_Asset.GetComponent<PrefabTestHolder>();
            holder.label = "unmarked";
            AssetDatabase.SaveAssets();
            Assert.DoesNotContain("label: unmarked", FileText());
            holder.label = "at exit";
            EditorUtility.SetDirty(holder);
            AssetFiles.SaveDirty(exit: true);
            Assert.DoesNotContain("label: at exit", FileText());
            Assert.True(EditorUtility.IsDirty(holder));
            holder.label = "saved alone";
            AssetDatabase.SaveAssetIfDirty(m_Asset);
            Assert.Contains("label: saved alone", FileText());
            Assert.False(EditorUtility.IsDirty(holder));
            holder.label = "saved";
            EditorUtility.SetDirty(holder);
            AssetDatabase.SaveAssets();
            Assert.Contains("label: saved", FileText());
            Assert.False(EditorUtility.IsDirty(holder));
            // SavePrefabAsset writes it clean too: a SaveAssets after it has nothing to write.
            holder.label = "saved by the prefab API";
            EditorUtility.SetDirty(holder);
            PrefabUtility.SavePrefabAsset(m_Asset);
            Assert.False(EditorUtility.IsDirty(holder));
        }

        /// <summary>The objects OnPostprocessPrefab adds get DontSaveInEditor (the 6000.0 Scripting
        /// API, AssetPostprocessor.OnPostprocessPrefab), keeping their other flags, and what the
        /// callbacks mark dirty is the import's: a later save does not write the import's result
        /// back into the prefab's source.</summary>
        [Fact]
        public void APrefabPostprocessorsAdditionsAreNotSavedIntoItsSource()
        {
            var hook = (0, typeof(AddingPostprocessor), typeof(AddingPostprocessor).GetMethod("Add", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic));
            var importer = AssetImporter.FromMeta(AssetPath, m_Guid, "PrefabImporter", TestYaml.DocumentBody("PrefabImporter:\n  userData: \n"));
            using (AssetPostprocessing.HooksForTests("OnPreprocessAsset", new List<(int, Type, System.Reflection.MethodInfo)>()))
            using (AssetPostprocessing.HooksForTests("OnPostprocessPrefab", new List<(int, Type, System.Reflection.MethodInfo)> { hook }))
            using (AssetImporter.Importing(AssetPath, importer))
                HierarchyPostprocessing.Run(m_File, model: false);
            var added = m_Asset.GetComponent<UnityEngine.SphereCollider>();
            Assert.NotNull(added);
            Assert.Equal(HideFlags.DontSaveInEditor | HideFlags.HideInInspector, added.hideFlags);
            Assert.False(EditorUtility.IsDirty(m_Asset));
            var holder = m_Asset.GetComponent<PrefabTestHolder>();
            // An Undo record the callbacks made dirties nothing once flushed.
            Undo.FlushDirtiness();
            Assert.False(EditorUtility.IsDirty(holder));
            holder.label = "after the import";
            EditorUtility.SetDirty(holder);
            AssetDatabase.SaveAssets();
            Assert.Contains("label: after the import", FileText());
            Assert.DoesNotContain("SphereCollider", FileText());
        }

        sealed class AddingPostprocessor : AssetPostprocessor
        {
            // Not a message name: other tests' editor domain must not see a postprocessor.
            void Add(GameObject root)
            {
                root.AddComponent<UnityEngine.SphereCollider>().hideFlags = HideFlags.HideInInspector;
                EditorUtility.SetDirty(root);
                var holder = root.GetComponent<PrefabTestHolder>();
                Undo.RecordObject(holder, "postprocess");
                holder.label = "from the import";
            }
        }

        /// <summary>A loaded prefab asset holding, under <paramref name="parent"/> (null: as its
        /// root, a variant), an instance of <paramref name="source"/>'s hierarchy: each object linked
        /// to its source object, with its values; its file on disk given the instance's PrefabInstance
        /// document (with <paramref name="modifications"/>: source file id, property path, value).</summary>
        (LoadedFile File, GameObject InstanceRoot) Dependent(LoadedFile file, LoadedFile source, GameObject sourceRoot, Transform parent, long baseId,
            params (long Target, string Path, string Value)[] modifications)
        {
            var data = new PrefabInstanceData { InAsset = true, SourceGuid = source.Guid, FileId = baseId };
            File.AppendAllText(Path.Combine(m_Project, file.Path), InstanceDocument(baseId, source.Guid, modifications));
            var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            foreach (var pair in source.Objects) if (pair.Value is not null) ids[pair.Value] = pair.Key;
            long next = baseId;
            GameObject Copy(GameObject from, Transform under)
            {
                GameObject go;
                using (ObjectRegistry.AsAssets())
                {
                    go = new GameObject(from.name, bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                    var t = (Transform)ComponentFactory.Create(typeof(Transform), go, deserializing: true);
                    t.IsPersistentAsset = true;
                    go.m_Transform = t;
                    go.m_Components.Add(t);
                    if (under != null)
                    {
                        t.m_Parent = under;
                        under.m_Children.Add(t);
                    }
                    t.m_LocalPosition = from.transform.m_LocalPosition;
                    PrefabLinks.Set(go, new PrefabLink { SourceGuid = source.Guid, SourceFileId = ids[from], Instance = data });
                    PrefabLinks.Set(t, new PrefabLink { SourceGuid = source.Guid, SourceFileId = ids[from.transform], Instance = data });
                    file.Objects[++next] = go;
                    file.Objects[++next] = t;
                    foreach (var c in from.m_Components)
                    {
                        if (c is Transform) continue;
                        var copy = ComponentFactory.Create(c.GetType(), go, deserializing: true);
                        copy.IsPersistentAsset = true;
                        go.m_Components.Add(copy);
                        if (c is PrefabTestHolder h) { ((PrefabTestHolder)copy).label = h.label; ((PrefabTestHolder)copy).count = h.count; }
                        PrefabLinks.Set(copy, new PrefabLink { SourceGuid = source.Guid, SourceFileId = ids[c], Instance = data });
                        file.Objects[++next] = copy;
                    }
                }
                m_Made.Add(go);
                foreach (var child in from.transform.m_Children) Copy(child.m_GameObject, go.transform);
                return go;
            }
            var instanceRoot = Copy(sourceRoot, parent);
            if (parent == null)
            {
                file.MainObject = instanceRoot;
                file.Roots.Add(instanceRoot);
            }
            return (file, instanceRoot);
        }

        LoadedFile NewDependentFile(string name)
        {
            var file = new LoadedFile { Path = "Assets/" + name + ".prefab", Guid = Guid.NewGuid().ToString("N") };
            File.WriteAllText(Path.Combine(m_Project, file.Path), UnityYamlText.Preamble);
            m_Dependents.Add(file);
            return file;
        }

        /// <summary>A PrefabInstance document as a prefab's file holds it.</summary>
        static string InstanceDocument(long id, string sourceGuid, (long Target, string Path, string Value)[] modifications)
        {
            var text = new System.Text.StringBuilder();
            text.Append("--- !u!1001 &").Append(id).Append("\nPrefabInstance:\n  m_ObjectHideFlags: 0\n  serializedVersion: 2\n  m_Modification:\n")
                .Append("    serializedVersion: 3\n    m_TransformParent: {fileID: 0}\n");
            if (modifications.Length == 0) text.Append("    m_Modifications: []\n");
            else
            {
                text.Append("    m_Modifications:\n");
                foreach (var (target, path, value) in modifications)
                    text.Append("    - target: {fileID: ").Append(target).Append(", guid: ").Append(sourceGuid).Append(", type: 3}\n      propertyPath: ")
                        .Append(path).Append("\n      value: ").Append(value).Append("\n      objectReference: {fileID: 0}\n");
            }
            text.Append("    m_RemovedComponents: []\n    m_RemovedGameObjects: []\n    m_AddedGameObjects: []\n    m_AddedComponents: []\n")
                .Append("  m_SourcePrefab: {fileID: 100100000, guid: ").Append(sourceGuid).Append(", type: 3}\n");
            return text.ToString();
        }

        /// <summary>A dependent made loaded, its file's text kept as it is then.</summary>
        void Loaded(LoadedFile file)
        {
            AssetDatabaseRuntime.AddLoaded(file);
            m_Seeds[file] = TextOf(file);
        }

        readonly Dictionary<LoadedFile, string> m_Seeds = new Dictionary<LoadedFile, string>();

        readonly List<LoadedFile> m_Dependents = new List<LoadedFile>();

        string TextOf(LoadedFile file) => File.ReadAllText(Path.Combine(m_Project, file.Path));

        List<string> CaptureWarnings(Action action)
        {
            var warnings = new List<string>();
            var logger = Debug.unityLogger;
            var previous = logger.logHandler;
            logger.logHandler = new WarningCapture(previous, warnings);
            try { action(); }
            finally { logger.logHandler = previous; }
            return warnings;
        }

        /// <summary>A variant of a prefab saved in the session reads the saved prefab's values, its
        /// unsaved change dropped, and is not written again in the session, by any save, with a
        /// warning naming both (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave
        /// prefab-dirty-saves dependentOwn.*, dependent.file: the Editor writes it unchanged).</summary>
        [Fact]
        public void AVariantIsNotWrittenAfterItsBaseIsSaved()
        {
            var (variant, root) = Dependent(NewDependentFile("Variant"), m_File, m_Asset, null, 1000);
            Loaded(variant);
            var own = root.GetComponent<PrefabTestHolder>();
            own.count = 30;
            EditorUtility.SetDirty(own);
            var holder = m_Asset.GetComponent<PrefabTestHolder>();
            holder.count = 21;
            holder.label = "base changed";
            Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null);
            Assert.Equal(21, own.count);
            Assert.Equal("base changed", own.label);
            Assert.False(EditorUtility.IsDirty(own));
            own.label = "after";
            EditorUtility.SetDirty(root);
            var warnings = CaptureWarnings(() =>
            {
                AssetDatabase.SaveAssets();
                PrefabUtility.SavePrefabAsset(root, out var saved);
                Assert.False(saved);
            });
            Assert.Equal(m_Seeds[variant], TextOf(variant));
            Assert.Contains(warnings, w => w.Contains("Assets/Variant.prefab is not saved: " + AssetPath + ", which it holds instances of, was saved in this session")
                && w.Contains("its changes since are not saved either"));
        }

        /// <summary>A prefab holding instances of the saved prefab both directly and through another
        /// prefab (a diamond) reads the saved values through both, and neither it nor the middle
        /// prefab is written; nor is one with a component added to its instance.</summary>
        [Fact]
        public void PrefabsHoldingTheSavedPrefabByAnyPathAreNotWritten()
        {
            var (middle, middleRoot) = Dependent(NewDependentFile("Middle"), m_File, m_Asset, null, 2000);
            Loaded(middle);
            var top = NewDependentFile("Top");
            GameObject topRoot;
            using (ObjectRegistry.AsAssets())
            {
                topRoot = new GameObject("Top", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var t = (Transform)ComponentFactory.Create(typeof(Transform), topRoot, deserializing: true);
                t.IsPersistentAsset = true;
                topRoot.m_Transform = t;
                topRoot.m_Components.Add(t);
                top.Objects[3000] = topRoot;
                top.Objects[3001] = t;
            }
            m_Made.Add(topRoot);
            top.MainObject = topRoot;
            top.Roots.Add(topRoot);
            var (_, direct) = Dependent(top, m_File, m_Asset, topRoot.transform, 3100);
            var (_, throughMiddle) = Dependent(top, middle, middleRoot, topRoot.transform, 3200);
            Loaded(top);
            var (added, addedRoot) = Dependent(NewDependentFile("Added"), m_File, m_Asset, null, 4000);
            Loaded(added);
            addedRoot.AddComponent<SphereCollider>();
            m_Asset.GetComponent<PrefabTestHolder>().label = "saved";
            var refreshWarnings = CaptureWarnings(() => Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null));
            Assert.Equal("saved", middleRoot.GetComponent<PrefabTestHolder>().label);
            Assert.Equal("saved", direct.GetComponent<PrefabTestHolder>().label);
            Assert.Equal("saved", throughMiddle.GetComponent<PrefabTestHolder>().label);
            // The component added to an instance and not saved is kept, and said.
            Assert.Contains(refreshWarnings, w => w.Contains("Assets/Added.prefab keeps 1 object added to it and not saved after " + AssetPath + " was saved"));
            Assert.DoesNotContain(refreshWarnings, w => w.Contains("Assets/Top.prefab keeps") || w.Contains("Assets/Middle.prefab keeps"));
            // A prefab loaded since, holding the one whose refresh kept something, is not written;
            // one holding a prefab refreshed in full is.
            Object.DestroyImmediate(addedRoot.GetComponent<SphereCollider>(), true);
            var (onAdded, _) = Dependent(NewDependentFile("OnAdded"), added, addedRoot, null, 4500);
            Loaded(onAdded);
            Assert.Contains("Assets/Added.prefab, which it holds instances of, is held as it was before " + AssetPath + " was saved in this session", PrefabAssets.Refusal(onAdded));
            var (onMiddle, _) = Dependent(NewDependentFile("OnMiddle"), middle, middleRoot, null, 4700);
            Loaded(onMiddle);
            Assert.Null(PrefabAssets.Refusal(onMiddle));
            foreach (var root in new[] { middleRoot, topRoot, addedRoot }) EditorUtility.SetDirty(root);
            var warnings = CaptureWarnings(() => AssetDatabase.SaveAssets());
            Assert.Equal(m_Seeds[middle], TextOf(middle));
            Assert.Equal(m_Seeds[top], TextOf(top));
            Assert.Equal(m_Seeds[added], TextOf(added));
            foreach (var name in new[] { "Middle", "Top", "Added" })
                Assert.Contains(warnings, w => w.Contains("Assets/" + name + ".prefab is not saved: " + AssetPath + ", which it holds instances of, was saved in this session"));
        }

        /// <summary>The prefab file of a variant of the test's prefab, not loaded: a
        /// PrefabInstance document naming it, listed by the asset database.</summary>
        LoadedFile UnloadedVariantFile(string name, out LoadedFile asLoaded, out GameObject asLoadedRoot)
        {
            // Its objects, to make the instances of it a loaded prefab holds; never published.
            (asLoaded, asLoadedRoot) = Dependent(NewDependentFile(name), m_File, m_Asset, null, 6000);
            AssetDatabase.List("[{\"guid\":\"" + asLoaded.Guid + "\",\"path\":\"" + asLoaded.Path + "\",\"kind\":\"prefab\"},"
                + "{\"guid\":\"" + m_Guid + "\",\"path\":\"" + AssetPath + "\",\"kind\":\"prefab\"}]");
            return asLoaded;
        }

        /// <summary>A prefab holding instances of the saved prefab only through a prefab that is not
        /// loaded (its variant's variant) is found through the files, and is not written in the
        /// session, by any save, with a warning; finding it loads nothing.</summary>
        [Fact]
        public void APrefabHoldingTheSavedPrefabThroughAnUnloadedOneIsNotWritten()
        {
            try
            {
                var v1 = UnloadedVariantFile("V1", out var v1File, out var v1Root);
                var (v2, v2Root) = Dependent(NewDependentFile("V2"), v1File, v1Root, null, 7000);
                Loaded(v2);
                var chain = PrefabAssets.Chain(v2.Guid);
                Assert.Contains(v1.Guid, chain);
                Assert.Contains(m_Guid, chain);
                Assert.False(AssetDatabaseRuntime.IsLoaded(v1.Guid));
                m_Asset.GetComponent<PrefabTestHolder>().count = 21;
                CaptureWarnings(() => Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null));
                EditorUtility.SetDirty(v2Root);
                var warnings = CaptureWarnings(() =>
                {
                    AssetDatabase.SaveAssets();
                    PrefabUtility.SavePrefabAsset(v2Root, out var saved);
                    Assert.False(saved);
                });
                Assert.Equal(m_Seeds[v2], TextOf(v2));
                Assert.Contains(warnings, w => w.Contains("Assets/V2.prefab is not saved: " + AssetPath + ", which it holds instances of, was saved in this session"));
            }
            finally
            {
                AssetDatabase.Invalidate();
            }
        }

        /// <summary>One SaveAssets with the prefab and a prefab holding it through a clean prefab not
        /// loaded both dirty writes the prefab first, whatever their paths' order, then refuses the
        /// other: the order follows the files' nesting.</summary>
        [Fact]
        public void SaveAssetsOrdersThroughPrefabsNotLoaded()
        {
            try
            {
                UnloadedVariantFile("V1", out var v1File, out var v1Root);
                var (v2, v2Root) = Dependent(NewDependentFile("A_V2"), v1File, v1Root, null, 7000);
                Loaded(v2);
                var holder = m_Asset.GetComponent<PrefabTestHolder>();
                holder.count = 45;
                EditorUtility.SetDirty(holder);
                EditorUtility.SetDirty(v2Root);
                var warnings = CaptureWarnings(() => AssetDatabase.SaveAssets());
                Assert.Contains("count: 45", FileText());
                Assert.Equal(m_Seeds[v2], TextOf(v2));
                Assert.Contains(warnings, w => w.Contains("Assets/A_V2.prefab is not saved: " + AssetPath + ", which it holds instances of, was saved in this session"));
            }
            finally
            {
                AssetDatabase.Invalidate();
            }
        }

        /// <summary>A variant whose file holds an override written earlier in the session reads it
        /// after its base is saved (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave
        /// prefab-dirty-saves own6.afterBaseSave): its instance takes its file's modifications.</summary>
        [Fact]
        public void ADependentKeepsTheOverridesItsFileHasAfterItsSourceIsSaved()
        {
            var (own, root) = Dependent(NewDependentFile("Own"), m_File, m_Asset, null, 8000, (102, "count", "31"));
            Loaded(own);
            var holder = root.GetComponent<PrefabTestHolder>();
            // As written earlier in the session: the file has the override, the loaded instance's
            // modifications are those it was read with.
            holder.count = 31;
            m_Asset.GetComponent<PrefabTestHolder>().count = 26;
            m_Asset.GetComponent<PrefabTestHolder>().label = "own base";
            CaptureWarnings(() => Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null));
            Assert.Equal(31, holder.count);
            Assert.Equal("own base", holder.label);
        }

        /// <summary>A component the saved prefab gained is made in its loaded variant, and the
        /// variant's own values are kept: the refresh takes the components the variant removes from
        /// its file, not from what it lacks now.</summary>
        [Fact]
        public void ADependentTakesAComponentItsSourceGained()
        {
            var (variant, root) = Dependent(NewDependentFile("Gains"), m_File, m_Asset, null, 9000);
            Loaded(variant);
            var gained = (SphereCollider)AssetComponent(m_Asset, typeof(SphereCollider), 150);
            m_Asset.GetComponent<PrefabTestHolder>().count = 27;
            var warnings = CaptureWarnings(() => Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null));
            Assert.NotNull(root.GetComponent<SphereCollider>());
            Assert.Equal(27, root.GetComponent<PrefabTestHolder>().count);
            Assert.DoesNotContain(warnings, w => w.Contains("Assets/Gains.prefab keeps"));
            Object.DestroyImmediate(gained, true);
        }

        /// <summary>A prefab loaded after the save of a prefab it holds is written as usual.</summary>
        [Fact]
        public void APrefabLoadedAfterItsSourceIsSavedIsWritten()
        {
            m_Asset.GetComponent<PrefabTestHolder>().count = 28;
            Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null);
            var (later, root) = Dependent(NewDependentFile("Later"), m_File, m_Asset, null, 9500);
            Loaded(later);
            var warnings = CaptureWarnings(() =>
            {
                PrefabUtility.SavePrefabAsset(root, out var saved);
                Assert.True(saved);
            });
            Assert.DoesNotContain(warnings, w => w.Contains("is not saved"));
            Assert.NotEqual(m_Seeds[later], TextOf(later));
        }

        /// <summary>A prefab loaded after a save, or a new prefab, holding instances of a prefab
        /// whose refresh could not give all its reload gives is not written, and says so; one whose
        /// held prefab was refreshed in full is.</summary>
        [Fact]
        public void APrefabHoldingAnIncompletelyRefreshedOneIsNotWritten()
        {
            var (later, root) = Dependent(NewDependentFile("Later"), m_File, m_Asset, null, 9600);
            Loaded(later);
            PrefabAssets.MarkStaleForTests(m_File, "Assets/Base.prefab", incomplete: true);
            var warnings = CaptureWarnings(() =>
            {
                PrefabUtility.SavePrefabAsset(root, out var saved);
                Assert.False(saved);
                var inst = Instance();
                Assert.Null(PrefabAssets.Create("Assets/New.prefab", inst));
            });
            Assert.Equal(m_Seeds[later], TextOf(later));
            Assert.False(File.Exists(Path.Combine(m_Project, "Assets/New.prefab")));
            Assert.Contains(warnings, w => w.Contains("Assets/Later.prefab is not saved: " + AssetPath + ", which it holds instances of, is held as it was before Assets/Base.prefab was saved in this session"));
            Assert.Contains(warnings, w => w.Contains("Assets/New.prefab is not saved: " + AssetPath + ", which it holds instances of, is held as it was before Assets/Base.prefab was saved in this session"));
            PrefabAssets.MarkStaleForTests(m_File, "Assets/Base.prefab", incomplete: false);
            warnings = CaptureWarnings(() =>
            {
                PrefabUtility.SavePrefabAsset(root, out var saved);
                Assert.True(saved);
            });
            Assert.DoesNotContain(warnings, w => w.Contains("is not saved"));
        }

        /// <summary>A prefab held stale is not given its contents (refused before the asset takes
        /// them); a plain hierarchy saved over it replaces what it held and is written.</summary>
        [Fact]
        public void ContentsOfAStalePrefabAreRefusedAndAHierarchyOverItIsWritten()
        {
            var before = FileText();
            PrefabAssets.MarkStaleForTests(m_File, "Assets/Base.prefab");
            var contentsRoot = PrefabContents.Load(m_File, AssetPath);
            var contents = PrefabContents.Of(contentsRoot);
            contentsRoot.GetComponent<PrefabTestHolder>().count = 55;
            var warnings = CaptureWarnings(() => Assert.False(PrefabContents.Save(contents)));
            PrefabContents.Unload(contentsRoot);
            Assert.Equal(3, m_Asset.GetComponent<PrefabTestHolder>().count);
            Assert.Equal(before, FileText());
            Assert.Contains(warnings, w => w.Contains(AssetPath + " is not saved: Assets/Base.prefab, which it holds instances of, was saved in this session"));
            var plain = new GameObject("Plain");
            m_Made.Add(plain);
            warnings = CaptureWarnings(() => Assert.True(PrefabContents.Replace(plain, m_File)));
            Assert.DoesNotContain(warnings, w => w.Contains("is not saved"));
            Assert.NotEqual(before, FileText());
            Assert.Null(PrefabAssets.Refusal(m_File));
        }

        /// <summary>A hierarchy saved over a prefab whose file nests a prefab held with what its
        /// refresh kept is written: what decides is what the hierarchy holds, not the file it
        /// replaces.</summary>
        [Fact]
        public void AHierarchyOverAPrefabIsJudgedByWhatItHolds()
        {
            var (x, _) = Dependent(NewDependentFile("X"), m_File, m_Asset, null, 9800);
            Loaded(x);
            PrefabAssets.MarkStaleForTests(x, "Assets/Base.prefab", incomplete: true);
            File.AppendAllText(Path.Combine(m_Project, AssetPath), InstanceDocument(9900, x.Guid, Array.Empty<(long, string, string)>()));
            Assert.NotNull(PrefabAssets.Refusal(m_File));
            var plain = new GameObject("Plain");
            m_Made.Add(plain);
            var warnings = CaptureWarnings(() => Assert.True(PrefabContents.Replace(plain, m_File)));
            Assert.DoesNotContain(warnings, w => w.Contains("is not saved"));
        }

        /// <summary>A hierarchy saved over a variant whose base is held with what its refresh kept
        /// is refused before the variant's objects change: the variant's root keeps its base.</summary>
        [Fact]
        public void AHierarchyOverAVariantOfAnIncompletelyRefreshedBaseIsRefusedFirst()
        {
            var (variant, root) = Dependent(NewDependentFile("Over"), m_File, m_Asset, null, 9950);
            Loaded(variant);
            PrefabAssets.MarkStaleForTests(m_File, "Assets/Base.prefab", incomplete: true);
            var plain = new GameObject("Plain");
            m_Made.Add(plain);
            var warnings = CaptureWarnings(() => Assert.False(PrefabContents.Replace(plain, variant)));
            Assert.NotNull(root.GetComponent<PrefabTestHolder>());
            Assert.Equal(1, root.transform.childCount);
            Assert.Equal(m_Seeds[variant], TextOf(variant));
            Assert.Contains(warnings, w => w.Contains("Assets/Over.prefab is not saved: " + AssetPath + ", which it holds instances of, is held as it was before Assets/Base.prefab was saved in this session"));
        }

        /// <summary>A prefab held stale is refused before an apply changes anything: the instance
        /// keeps its override, the prefab its value and its file.</summary>
        [Fact]
        public void AnApplyToAStalePrefabChangesNothing()
        {
            var scene = Instance();
            var before = FileText();
            PrefabAssets.MarkStaleForTests(m_File, "Assets/Base.prefab");
            var instance = scene.GetComponent<PrefabTestHolder>();
            instance.count = 77;
            PrefabUtility.RecordPrefabInstancePropertyModifications(instance);
            var warnings = CaptureWarnings(() => PrefabUtility.ApplyPropertyOverride(new SerializedObject(instance).FindProperty("count"), AssetPath, InteractionMode.AutomatedAction));
            Assert.Equal(3, m_Asset.GetComponent<PrefabTestHolder>().count);
            Assert.Equal(77, instance.count);
            Assert.Contains(PrefabUtility.GetPropertyModifications(scene), m => m.propertyPath == "count" && m.value == "77");
            Assert.Equal(before, FileText());
            Assert.Contains(warnings, w => w.Contains(AssetPath + " is not saved: Assets/Base.prefab, which it holds instances of, was saved in this session"));
        }

        /// <summary>One SaveAssets with a prefab and its variant both dirty writes the prefab first,
        /// then not the variant, whatever their paths' order; the order puts held prefabs first, a
        /// diamond included, the others by path.</summary>
        [Fact]
        public void SaveAssetsWritesAPrefabBeforeThoseHoldingIt()
        {
            var (variant, root) = Dependent(NewDependentFile("A_Variant"), m_File, m_Asset, null, 5000);
            Loaded(variant);
            var holder = m_Asset.GetComponent<PrefabTestHolder>();
            holder.count = 44;
            EditorUtility.SetDirty(holder);
            EditorUtility.SetDirty(root);
            CaptureWarnings(() => AssetDatabase.SaveAssets());
            Assert.Contains("count: 44", FileText());
            Assert.Equal(m_Seeds[variant], TextOf(variant));
            var held = new Dictionary<string, string[]>
            {
                ["top"] = new[] { "s", "middle" },
                ["middle"] = new[] { "s" },
                ["s"] = new string[0],
                ["other"] = new string[0],
            };
            Assert.Equal(new[] { "s", "middle", "top", "other" },
                PrefabAssets.SourcesFirst(new[] { ("top", "Assets/A.prefab"), ("middle", "Assets/B.prefab"), ("s", "Assets/Z.prefab"), ("other", "Assets/Y.asset") }, g => held[g]));
        }

        /// <summary>A prefab that could not take a source prefab it holds instances of as that
        /// was saved is not written, by any save, and says so naming both.</summary>
        [Fact]
        public void APrefabLeftBehindByItsSourceIsNotWritten()
        {
            var before = FileText();
            var warnings = new List<string>();
            var logger = Debug.unityLogger;
            var previous = logger.logHandler;
            logger.logHandler = new WarningCapture(previous, warnings);
            try
            {
                PrefabAssets.MarkStaleForTests(m_File, "Assets/Base.prefab");
                var holder = m_Asset.GetComponent<PrefabTestHolder>();
                holder.label = "stale";
                EditorUtility.SetDirty(holder);
                PrefabUtility.SavePrefabAsset(m_Asset, out var saved);
                Assert.False(saved);
                AssetDatabase.SaveAssets();
                Assert.Equal(before, FileText());
                Assert.Contains(warnings, w => w.Contains(AssetPath + " is not saved: Assets/Base.prefab, which it holds instances of, was saved in this session"));
            }
            finally
            {
                logger.logHandler = previous;
            }
        }

        sealed class WarningCapture : ILogHandler
        {
            readonly ILogHandler m_Inner;
            readonly List<string> m_Warnings;

            internal WarningCapture(ILogHandler inner, List<string> warnings)
            {
                m_Inner = inner;
                m_Warnings = warnings;
            }

            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                if (type == LogType.Warning || type == LogType.Error) m_Warnings.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
                m_Inner.LogFormat(type, context, format, args);
            }

            public void LogException(Exception exception, Object context) => m_Inner.LogException(exception, context);
        }

        /// <summary>A component added to a prefab asset's GameObject makes it dirty (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/scenesave prefab-dirty-saves structure.*), not
        /// one an import's postprocessor adds.</summary>
        [Fact]
        public void AComponentAddedToAPrefabAssetMakesItDirtyOutsideImports()
        {
            using (ScriptedImports.Scope())
                m_AssetPart.AddComponent<UnityEngine.BoxCollider>();
            Assert.False(EditorUtility.IsDirty(m_AssetPart));
            m_AssetPart.AddComponent<UnityEngine.SphereCollider>();
            Assert.True(EditorUtility.IsDirty(m_AssetPart));
            EditorUtility.ClearDirty(m_AssetPart);
            // An imported model's GameObject is not made dirty (unmeasured).
            var model = new LoadedFile { Path = "Assets/Model.fbx", Guid = Guid.NewGuid().ToString("N") };
            GameObject modelRoot;
            using (ObjectRegistry.AsAssets())
            {
                modelRoot = new GameObject("Model", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var t = (Transform)ComponentFactory.Create(typeof(Transform), modelRoot, deserializing: true);
                t.IsPersistentAsset = true;
                modelRoot.m_Transform = t;
                modelRoot.m_Components.Add(t);
            }
            m_Made.Add(modelRoot);
            model.Objects[1] = modelRoot;
            model.MainObject = modelRoot;
            model.Roots.Add(modelRoot);
            AssetDatabaseRuntime.AddLoaded(model);
            try
            {
                modelRoot.AddComponent<UnityEngine.SphereCollider>();
                Assert.False(EditorUtility.IsDirty(modelRoot));
            }
            finally { AssetDatabaseRuntime.Invalidate(model.Guid); }
        }

        [Fact]
        public void ApplyingOnAPlainObjectOrSavingToABadPathThrowsAsTheEditor()
        {
            var plain = new GameObject("Plain");
            m_Made.Add(plain);
            var e = Assert.Throws<ArgumentException>(() => PrefabUtility.ApplyPrefabInstance(plain, InteractionMode.AutomatedAction));
            Assert.Equal("Calling apply or revert methods on an object which is not part of a Prefab instance is not supported.\nParameter name: prefabInstanceObject",
                MonoExceptions.MessageOf(e));
            Assert.Equal("Given path is not valid: 'Assets/Bad.asset'",
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(plain, "Assets/Bad.asset")).Message);
            Assert.Equal("Given path does not exist: 'Assets/Missing/Plain.prefab'",
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(plain, "Assets/Missing/Plain.prefab")).Message);
            Assert.Equal("Value cannot be null.\nParameter name: Parameter root is null",
                MonoExceptions.MessageOf(Assert.Throws<ArgumentNullException>(() => PrefabUtility.SaveAsPrefabAsset(null, AssetPath))));
            Assert.Equal("Specified object is not part of Prefab contents",
                Assert.Throws<ArgumentException>(() => PrefabUtility.UnloadPrefabContents(plain)).Message);
        }

        [Fact]
        public void SavedContentsAreThePrefabAndUnloadedContentsAreGone()
        {
            var instance = Instance();
            var contents = PrefabUtility.LoadPrefabContents(AssetPath);
            Assert.True(EditorSceneManager.IsPreviewScene(contents.scene));
            Assert.False(PrefabUtility.IsPartOfPrefabAsset(contents));
            contents.GetComponent<PrefabTestHolder>().label = "from contents";
            Assert.Same(m_Asset, PrefabUtility.SaveAsPrefabAsset(contents, AssetPath));
            PrefabUtility.UnloadPrefabContents(contents);
            Assert.True(contents == null);
            Assert.Equal("from contents", m_Asset.GetComponent<PrefabTestHolder>().label);
            Assert.Equal("from contents", instance.GetComponent<PrefabTestHolder>().label);
            Assert.Contains("label: from contents", FileText());
        }

        [Fact]
        public void ContentsLiveInASceneNamedAfterThePrefabAndClosingItUnloadsThem()
        {
            int previews = EditorSceneManager.previewSceneCount;
            var contents = PrefabUtility.LoadPrefabContents(AssetPath);
            var scene = contents.scene;
            Assert.Equal((System.IO.Path.GetFileNameWithoutExtension(AssetPath), AssetPath, true, 1), (scene.name, scene.path, scene.isLoaded, scene.rootCount));
            Assert.Equal(previews + 1, EditorSceneManager.previewSceneCount);
            Assert.True(EditorSceneManager.ClosePreviewScene(scene));
            Assert.True(contents == null);
            Assert.False(scene.IsValid());
            Assert.Equal(previews, EditorSceneManager.previewSceneCount);
            // They are contents no longer.
            Assert.Equal("Specified object is not part of Prefab contents",
                Assert.Throws<ArgumentException>(() => PrefabUtility.UnloadPrefabContents(contents)).Message);
        }

        [Fact]
        public void TheEditScopeSavesItsContentsToThePrefabAndUnloadsThem()
        {
            int previews = EditorSceneManager.previewSceneCount;
            GameObject root;
            using (var scope = new PrefabUtility.EditPrefabContentsScope(AssetPath))
            {
                root = scope.prefabContentsRoot;
                Assert.Equal(AssetPath, scope.assetPath);
                Assert.True(EditorSceneManager.IsPreviewScene(root.scene));
                root.GetComponent<PrefabTestHolder>().label = "from the scope";
            }
            Assert.True(root == null);
            Assert.Equal(previews, EditorSceneManager.previewSceneCount);
            Assert.Equal("from the scope", m_Asset.GetComponent<PrefabTestHolder>().label);
            Assert.Contains("label: from the scope", FileText());
        }

        /// <summary>A new prefab's file is a copy of the hierarchy: the root named after the file,
        /// references inside it to the copies, to a scene object outside it as none, a random id
        /// per object; the hierarchy itself stays a plain one with its name.</summary>
        [Fact]
        public void ANewPrefabIsACopyOfThePlainHierarchyNamedAfterItsFile()
        {
            var made = new GameObject("Made");
            var part = new GameObject("Made Part");
            var outside = new GameObject("Outside");
            m_Made.Add(made);
            m_Made.Add(outside);
            part.transform.SetParent(made.transform, false);
            var holder = made.AddComponent<PrefabTestHolder>();
            holder.link = part.transform;
            holder.label = "made";
            part.AddComponent<SphereCollider>().radius = 2f;
            var second = made.AddComponent<PrefabTestHolder>();
            second.link = outside.transform;
            var text = PrefabAssets.NewPrefabText("Assets/Other.prefab", made);
            var docs = UnityYamlText.Parse(text);
            Assert.Equal(7, docs.Count);
            Assert.Equal(7, new HashSet<long>(docs.ConvertAll(d => d.FileId)).Count);
            Assert.DoesNotContain(0L, docs.ConvertAll(d => d.FileId));
            var names = docs.FindAll(d => d.ClassName == "GameObject").ConvertAll(d => d.Body.Get("m_Name").Text);
            Assert.Contains("Other", names);
            Assert.Contains("Made Part", names);
            var partTransform = docs.Find(d => d.ClassName == "Transform" && d.Body.Get("m_Father").Get("fileID").Text != "0");
            var scripts = docs.FindAll(d => d.ClassName == "MonoBehaviour");
            Assert.Equal("{fileID: " + partTransform.FileId + "}", scripts.Find(d => d.Body.Get("label").Text == "made").Body.Get("link").Raw);
            Assert.Equal("{fileID: 0}", scripts.Find(d => d.Body.Get("label").Text == "plain").Body.Get("link").Raw);
            Assert.Contains("m_Radius: 2", text);
            Assert.Equal("Made", made.name);
            Assert.False(PrefabUtility.IsPartOfAnyPrefab(made));
            Assert.False(made.IsPersistentAsset);
        }

        /// <summary>A new variant's file is the instance's PrefabInstance alone, with no parent and
        /// its root named after the file; the instance keeps its name and its document's id.</summary>
        [Fact]
        public void ANewVariantIsTheInstancesModificationsWithTheRootNamedAfterItsFile()
        {
            var parent = new GameObject("Parent");
            m_Made.Add(parent);
            var instance = Instance();
            instance.transform.SetParent(parent.transform, false);
            instance.transform.localPosition = new Vector3(8f, 0f, 0f);
            var data = PrefabLinks.Of(instance).Instance;
            data.FileId = 55;
            var text = PrefabAssets.NewPrefabText("Assets/ThingVariant.prefab", instance);
            var docs = UnityYamlText.Parse(text);
            var doc = Assert.Single(docs);
            Assert.Equal("PrefabInstance", doc.ClassName);
            Assert.NotEqual(55L, doc.FileId);
            var modification = doc.Body.Get("m_Modification");
            Assert.Equal("{fileID: 0}", modification.Get("m_TransformParent").Raw);
            var mods = modification.Get("m_Modifications").Items;
            var name = mods.Find(m => m.Get("propertyPath").Text == "m_Name");
            Assert.Equal("ThingVariant", name.Get("value").Text);
            Assert.Equal("{fileID: 100, guid: " + m_Guid + ", type: 3}", name.Get("target").Raw);
            Assert.Equal("8", mods.Find(m => m.Get("propertyPath").Text == "m_LocalPosition.x").Get("value").Text);
            Assert.Equal("{fileID: 100100000, guid: " + m_Guid + ", type: 3}", doc.Body.Get("m_SourcePrefab").Raw);
            Assert.Equal("Thing", instance.name);
            Assert.Equal(55L, data.FileId);
        }

        /// <summary>A hierarchy shaped like a prefab and connected to it keeps its values: a script's
        /// reference that differs from the prefab's is a stored modification (create-assets
        /// outside.*). Afterwards, as Unity documents for RecordPrefabInstancePropertyModifications,
        /// a script change is no modification until recorded (control: once recorded it is).</summary>
        [Fact]
        public void AConnectedHierarchyStoresItsDifferencesAndLaterScriptChangesNeedARecord()
        {
            var outside = new GameObject("Outside");
            var plain = new GameObject("Thing");
            m_Made.Add(outside);
            m_Made.Add(plain);
            var part = new GameObject("Part");
            part.transform.SetParent(plain.transform, false);
            part.transform.localPosition = new Vector3(0f, 1f, 0f);
            part.AddComponent<BoxCollider>();
            var holder = plain.AddComponent<PrefabTestHolder>();
            holder.link = outside.transform;
            PrefabUtility.Connect(plain, m_Asset, InteractionMode.AutomatedAction);
            Assert.True(PrefabUtility.IsOutermostPrefabInstanceRoot(plain));
            Assert.Same(outside.transform, holder.link);
            string Paths() => string.Join(",", Array.ConvertAll(PrefabUtility.GetPropertyModifications(plain), m => m.propertyPath));
            var link = Array.Find(PrefabUtility.GetPropertyModifications(plain), m => m.propertyPath == "link");
            Assert.NotNull(link);
            Assert.Same(outside.transform, link.objectReference);
            Assert.DoesNotContain("label", Paths().Split(','));
            holder.label = "later";
            Assert.DoesNotContain("label", Paths().Split(','));
            PrefabUtility.RecordPrefabInstancePropertyModifications(holder);
            Assert.Contains("label", Paths().Split(','));
        }

        /// <summary>A new prefab holding an instance writes it as a new instance of the file: its
        /// PrefabInstance under the outer Transform with its overrides, the added component and
        /// GameObject listed and written, the instance keeping its own document id (prefab-nested
        /// Outer.prefab); a variant lists its removed component (RichVariant.prefab).</summary>
        [Fact]
        public void NewPrefabsWriteTheInstancesTheyHold()
        {
            var outer = new GameObject("Outer");
            m_Made.Add(outer);
            var nested = Instance();
            nested.transform.SetParent(outer.transform, false);
            nested.transform.localPosition = new Vector3(1f, 2f, 3f);
            nested.AddComponent<SphereCollider>().radius = 4f;
            var extra = new GameObject("Extra");
            extra.transform.SetParent(nested.transform, false);
            var data = PrefabLinks.Of(nested).Instance;
            data.FileId = 77;
            var docs = UnityYamlText.Parse(PrefabAssets.NewPrefabText("Assets/Outer.prefab", outer));
            var instance = Assert.Single(docs, d => d.ClassName == "PrefabInstance");
            Assert.NotEqual(77L, instance.FileId);
            Assert.Equal(77L, data.FileId);
            var outerTransform = docs.Find(d => d.ClassName == "Transform" && d.Body.Get("m_Father").Raw == "{fileID: 0}");
            var modification = instance.Body.Get("m_Modification");
            Assert.Equal("{fileID: " + outerTransform.FileId + "}", modification.Get("m_TransformParent").Raw);
            var addedComponent = Assert.Single(modification.Get("m_AddedComponents").Items);
            var sphere = docs.Find(d => d.ClassName == "SphereCollider");
            Assert.Equal("{fileID: " + sphere.FileId + "}", addedComponent.Get("addedObject").Raw);
            var addedObject = Assert.Single(modification.Get("m_AddedGameObjects").Items);
            var extraTransform = docs.Find(d => d.ClassName == "Transform" && d.FileId == SceneFiles.ParseFileId(addedObject.Get("addedObject")));
            var stand = docs.Find(d => d.FileId == SceneFiles.ParseFileId(extraTransform.Body.Get("m_Father")));
            Assert.EndsWith(" stripped", stand.Header);
            Assert.Equal("Outer", docs.Find(d => d.ClassName == "GameObject" && !d.Header.EndsWith(" stripped") && d.Body.Get("m_Name").Text != "Extra").Body.Get("m_Name").Text);

            var variantSource = Instance();
            Object.DestroyImmediate(variantSource.transform.Find("Part").GetComponent<BoxCollider>());
            var variant = UnityYamlText.Parse(PrefabAssets.NewPrefabText("Assets/RichVariant.prefab", variantSource));
            var removed = Assert.Single(Assert.Single(variant, d => d.ClassName == "PrefabInstance").Body.Get("m_Modification").Get("m_RemovedComponents").Items);
            Assert.Equal("{fileID: 202, guid: " + m_Guid + ", type: 3}", removed.Raw);
        }

        sealed class Errors : ILogHandler
        {
            internal readonly List<string> Lines = new List<string>();
            public void LogException(Exception exception, Object context) => Lines.Add(exception.Message);
            public void LogFormat(LogType logType, Object context, string format, params object[] args) => Lines.Add(string.Format(format, args));
        }

        /// <summary>A save keeps the file's entry of a GameObject added to an instance (its place:
        /// insertIndex 0 stays) while it stays where it was; one moved to another of the instance's
        /// objects, or among the prefab's children with an entry after them, fails the save with
        /// its reason.</summary>
        [Fact]
        public void ASaveKeepsAnAddedObjectsPlaceAndRefusesAMovedOne()
        {
            var holder = new GameObject("Holder");
            m_Made.Add(holder);
            var instance = Instance();
            instance.transform.SetParent(holder.transform, false);
            var added = new GameObject("Added");
            added.transform.SetParent(instance.transform, false);
            var target = new SceneFiles.WriteTarget
            {
                Path = "Assets/Holder.prefab",
                FileIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance),
                StrippedIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance),
                Roots = new List<GameObject> { holder },
            };
            PrefabLinks.Of(instance).Instance.FileId = 0;
            var first = SceneFiles.Write(target);
            Assert.Contains("    - targetCorrespondingSourceObject: {fileID: 101, guid: " + m_Guid + ", type: 3}\n      insertIndex: -1\n", first);
            var file = Path.Combine(m_Project, "Assets", "Holder.prefab");
            File.WriteAllText(file, first.Replace("insertIndex: -1", "insertIndex: 0"));
            // At index 0, where a load places the entry.
            added.transform.SetSiblingIndex(0);
            var kept = SceneFiles.Write(target);
            Assert.Contains("      insertIndex: 0\n", kept);
            Assert.DoesNotContain("insertIndex: -1", kept);

            var errors = new Errors();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = errors;
            try
            {
                added.transform.SetParent(instance.transform.Find("Part"), false);
                Assert.Null(SceneFiles.Write(target));
                Assert.Contains(errors.Lines, l => l.Contains("GameObjects added to a prefab instance and moved"));
                added.transform.SetParent(instance.transform, false);
                File.WriteAllText(file, first);
                added.transform.SetSiblingIndex(0);
                errors.Lines.Clear();
                Assert.Null(SceneFiles.Write(target));
                Assert.Contains(errors.Lines, l => l.Contains("GameObjects added to a prefab instance and moved"));

                // Two added after the prefab's children, then swapped: a load would place them in the
                // file's order, so the save is refused.
                added.transform.SetAsLastSibling();
                var second = new GameObject("Second");
                second.transform.SetParent(instance.transform, false);
                errors.Lines.Clear();
                var both = SceneFiles.Write(target);
                Assert.NotNull(both);
                File.WriteAllText(file, both);
                second.transform.SetSiblingIndex(added.transform.GetSiblingIndex());
                Assert.Null(SceneFiles.Write(target));
                Assert.Contains(errors.Lines, l => l.Contains("GameObjects added to a prefab instance and reordered"));
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
            }
        }

        /// <summary>An instance's file entry for another instance placed under its object (that
        /// instance's root Transform) stays through a save while that instance is still there; moved
        /// away, the save is refused with the reason (its new place is not measured).</summary>
        [Fact]
        public void ASaveKeepsTheEntryOfAnInstancePlacedUnderAnother()
        {
            var holder = new GameObject("Holder");
            m_Made.Add(holder);
            var outer = Instance();
            outer.transform.SetParent(holder.transform, false);
            var inner = Instance();
            inner.transform.SetParent(holder.transform, false);
            var target = new SceneFiles.WriteTarget
            {
                Path = "Assets/Holder.prefab",
                FileIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance),
                StrippedIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance),
                Roots = new List<GameObject> { holder },
            };
            var outerData = PrefabLinks.Of(outer).Instance;
            outerData.FileId = 0;
            PrefabLinks.Of(inner).Instance.FileId = 0;
            var docs = UnityYamlText.Parse(SceneFiles.Write(target));
            // The file lists the inner instance's root Transform (a stand-in) under the outer instance.
            const long InnerRoot = 999;
            target.FileIds[inner.transform] = InnerRoot;
            var outerDoc = docs.Find(d => d.FileId == outerData.FileId);
            var entry = YText.Map();
            entry.Add("targetCorrespondingSourceObject", SceneFiles.FlowValue("{fileID: 101, guid: " + m_Guid + ", type: 3}"));
            entry.Add("insertIndex", YText.Scalar("-1"));
            entry.Add("addedObject", SceneFiles.FlowValue("{fileID: " + InnerRoot + "}"));
            var list = YText.Seq();
            list.Items.Add(entry);
            outerDoc.Body.Get("m_Modification").Set("m_AddedGameObjects", list);
            var stand = new YTextDocument { Header = "--- !u!4 &" + InnerRoot + " stripped", ClassId = 4, FileId = InnerRoot, ClassName = "Transform", Body = YText.Map() };
            docs.Add(stand);
            var file = Path.Combine(m_Project, "Assets", "Holder.prefab");
            File.WriteAllText(file, UnityYamlText.Write(docs));
            inner.transform.SetParent(outer.transform, false);
            Assert.Contains("addedObject: {fileID: " + InnerRoot + "}", SceneFiles.Write(target));

            var errors = new Errors();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = errors;
            try
            {
                inner.transform.SetParent(holder.transform, false);
                Assert.Null(SceneFiles.Write(target));
                Assert.Contains(errors.Lines, l => l.Contains("an instance placed under a prefab instance's object and moved"));
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
            }
        }

        /// <summary>New prefabs whose instances are not measured on unmeasured release families are
        /// refused; on 6000.0 nested instances and removed GameObjects are written while a GameObject
        /// added among an instance's own children is refused.</summary>
        [Fact]
        public void NewPrefabsWithUnmeasuredInstancesAreRefused()
        {
            var outer = new GameObject("Outer");
            m_Made.Add(outer);
            var first = Instance();
            first.transform.SetParent(outer.transform, false);
            var second = Instance();
            second.transform.SetParent(first.transform.Find("Part"), false);
            using (TestRelease.Pin(TestRelease.Unmeasured))
                Assert.StartsWith("Unbound does not make new prefabs holding an instance under another instance's object yet",
                    Assert.Throws<NotSupportedException>(() => PrefabAssets.NewPrefabText("Assets/Outer.prefab", outer)).Message);
            Assert.NotNull(PrefabAssets.NewPrefabText("Assets/Outer.prefab", outer));
            second.transform.SetParent(outer.transform, false);
            PrefabLinks.Of(second).Instance.RemovedGameObjectRefs.Add(new ObjectRef(3, m_File.Guid, 3));
            using (TestRelease.Pin(TestRelease.Unmeasured))
                Assert.StartsWith("Unbound does not make new prefabs of instances with removed GameObjects yet",
                    Assert.Throws<NotSupportedException>(() => PrefabAssets.NewPrefabText("Assets/Outer.prefab", outer)).Message);
            Assert.NotNull(PrefabAssets.NewPrefabText("Assets/Outer.prefab", outer));
            PrefabLinks.Of(second).Instance.RemovedGameObjectRefs.Clear();
            var early = new GameObject("Early");
            early.transform.SetParent(first.transform, false);
            early.transform.SetSiblingIndex(0);
            var errors = new Errors();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = errors;
            try { Assert.Null(PrefabAssets.NewPrefabText("Assets/Outer.prefab", outer)); }
            finally { Debug.unityLogger.logHandler = previous; }
            Assert.Contains(errors.Lines, l => l.Contains("GameObjects added among a prefab instance's own"));
            early.transform.SetSiblingIndex(first.transform.childCount - 1);
            Assert.NotNull(PrefabAssets.NewPrefabText("Assets/Outer.prefab", outer));
        }

        /// <summary>Unity's argument checks (part of an instance, a folder at the path, a null path,
        /// connecting under StreamingAssets or a persistent object), and new prefabs that are not
        /// measured on unmeasured release families failing loudly before anything is written.</summary>
        [Fact]
        public void UnmeasuredNewPrefabsAreRefused()
        {
            // An asset listing without the new paths (the engine's is not connected in tests).
            AssetDatabase.List("[]");
            try { RefuseUnmeasuredNewPrefabs(); }
            finally { AssetDatabase.Invalidate(); }
        }

        void RefuseUnmeasuredNewPrefabs()
        {
            var plain = new GameObject("Plain");
            m_Made.Add(plain);
            // A variant of an instance holding another instance is refused on unmeasured release families.
            var holding = Instance();
            Instance().transform.SetParent(holding.transform, false);
            using (TestRelease.Pin(TestRelease.Unmeasured))
                Assert.StartsWith("Unbound does not make new prefab variants of instances holding other prefab instances yet",
                    Assert.Throws<NotSupportedException>(() => PrefabUtility.SaveAsPrefabAsset(holding, "Assets/Variant.prefab")).Message);
            // Unity's own argument checks, before the path's (its PrefabUtility C#).
            var part = Instance().transform.Find("Part").gameObject;
            Assert.Equal("Can't save part of a Prefab instance as a Prefab",
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(part, "Assets/Bad.asset")).Message);
            Assert.Equal("Can't save part of a Prefab instance as a Prefab",
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAssetAndConnect(part, "Assets/Part.prefab", InteractionMode.AutomatedAction)).Message);
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets/Folder.prefab"));
            Assert.Equal("Overwriting a folder with an Asset is not allowed: 'Assets/Folder.prefab'",
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(plain, "Assets/Folder.prefab")).Message);
            Assert.Equal("Value cannot be null.\nParameter name: path is null or empty",
                MonoExceptions.MessageOf(Assert.Throws<ArgumentNullException>(() => PrefabUtility.SaveAsPrefabAsset(plain, null))));
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets/StreamingAssets"));
            var streamed = new GameObject("Streamed");
            m_Made.Add(streamed);
            Assert.Equal("Can't connect a Prefab in the StreamingAssets folder to GameObjects in the scene. To save a Prefab to the StreamingAssets folder use SaveAsPrefabAsset instead.",
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAssetAndConnect(streamed, "Assets/StreamingAssets/Streamed.prefab", InteractionMode.AutomatedAction)).Message);
            // An asset folder of a registry package is immutable; a package the project does not have
            // is no asset folder, so its path does not exist.
            var packages = new List<UnityEditor.PackageManager.PackageInfo>(UnityEditor.PackageManager.PackageInfo.Registered);
            UnityEditor.PackageManager.PackageInfo.Register(new[] { UnityEditor.PackageManager.PackageInfo.Create("com.unity.ugui", "2.0.0",
                UnityEditor.PackageManager.PackageSource.Registry, "/cache/com.unity.ugui", null, null, null, null, null, true) });
            AssetDatabase.List("[{\"guid\":\"0000000000000000000000000000000c\",\"path\":\"Packages/com.unity.ugui/Runtime\",\"kind\":\"folder\"}]");
            try
            {
                Assert.Equal("Saving Prefab to immutable folder is not allowed: 'Packages/com.unity.ugui/Runtime/X.prefab'",
                    Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(plain, "Packages/com.unity.ugui/Runtime/X.prefab")).Message);
                Assert.Equal("Saving Prefab to immutable folder is not allowed: 'Packages/com.unity.ugui/X.prefab'",
                    Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(plain, "Packages/com.unity.ugui/X.prefab")).Message);
                Assert.Equal("Given path does not exist: 'Packages/com.unknown/X.prefab'",
                    Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(plain, "Packages/com.unknown/X.prefab")).Message);
            }
            finally
            {
                UnityEditor.PackageManager.PackageInfo.Register(packages);
                AssetDatabase.List("[]");
            }
            Assert.Equal("Can't save persistent Objects and connect them to the saved Prefab",
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAssetAndConnect(m_Asset, "Assets/Copy.prefab", InteractionMode.AutomatedAction)).Message);
            var fresh = new GameObject("Fresh");
            m_Made.Add(fresh);
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                Assert.Throws<NotSupportedException>(() => PrefabUtility.SaveAsPrefabAssetAndConnect(fresh, AssetPath, InteractionMode.AutomatedAction));
                Assert.Throws<NotSupportedException>(() => PrefabUtility.SaveAsPrefabAssetAndConnect(Instance(), "Assets/Connected.prefab", InteractionMode.AutomatedAction));
            }
#pragma warning disable CS0618
            // CreatePrefab takes SaveAsPrefabAsset's checks.
            Assert.Equal("Given path is not valid: 'Assets/Bad.asset'",
                Assert.Throws<ArgumentException>(() => PrefabUtility.CreatePrefab("Assets/Bad.asset", fresh)).Message);
            Assert.Equal("Given path is not valid: 'Assets/Bad.asset'",
                Assert.Throws<ArgumentException>(() => PrefabUtility.CreatePrefab("Assets/Bad.asset", fresh, ReplacePrefabOptions.ConnectToPrefab)).Message);
#pragma warning restore CS0618
            Assert.False(File.Exists(Path.Combine(m_Project, "Assets/Variant.prefab")));
            Assert.True(fresh.name == "Fresh" && !PrefabUtility.IsPartOfAnyPrefab(fresh));
        }

        [Fact]
        public void ReloadSceneRefusesUntitledAndInvalidScenes()
        {
            var reload = typeof(EditorSceneManager).GetMethod("ReloadScene", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.False((bool)reload.Invoke(null, new object[] { default(Scene) }));
            var untitled = new GameObject("untitled").scene;
            m_Made.Add(SceneManager.GetActiveScene().GetRootGameObjects()[^1]);
            if (string.IsNullOrEmpty(untitled.path))
            {
                var e = Assert.Throws<System.Reflection.TargetInvocationException>(() => reload.Invoke(null, new object[] { untitled }));
                Assert.IsType<ArgumentException>(e.InnerException);
                Assert.StartsWith("ReloadScene cannot be used with a scene that haven't been saved yet: ", e.InnerException.Message);
            }
        }

        [Fact]
        public void PrefabFileValuesUsesFileStemForRootAndRenameMainObjectHandlesPlainAndVariantPrefabs()
        {
            // FileValues returns the file's stem for the prefab root even when the disk YAML holds a
            // different m_Name (e.g. a copied prefab whose root m_Name has not been rewritten).
            var diskPath = Path.Combine(m_Project, AssetPath);
            var disk = File.ReadAllText(diskPath).Replace("  m_Name: Thing", "  m_Name: DifferentOnDisk");
            File.WriteAllText(diskPath, disk);
            var values = PrefabAssets.FileValues(m_File)(m_Asset);
            Assert.Equal("Thing", values["m_Name"].Text);

            // RenameMainObject: plain prefab with changed stem rewrites disk root m_Name and updates
            // loaded in-memory root name without dirtying; same stem leaves disk untouched.
            var metaPath = diskPath + ".meta";
            File.WriteAllText(metaPath,
                $"fileFormatVersion: 2\nguid: {m_Guid}\nPrefabImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
            EditorUtility.ClearDirty(m_Asset);
            AssetDatabase.RenameMainObject(AssetPath, "Assets/Sub/Thing.prefab");
            Assert.Contains("  m_Name: DifferentOnDisk", File.ReadAllText(diskPath));
            Assert.Equal("Thing", m_Asset.name);
            Assert.False(EditorUtility.IsDirty(m_Asset));

            var movedPath = Path.Combine(m_Project, "Assets/RenamedThing.prefab");
            File.Move(diskPath, movedPath);
            File.Move(metaPath, movedPath + ".meta");
            m_File.Path = "Assets/RenamedThing.prefab";
            AssetDatabase.RenameMainObject("Assets/RenamedThing.prefab", AssetPath);
            Assert.Contains("  m_Name: RenamedThing", File.ReadAllText(movedPath));
            Assert.DoesNotContain("  m_Name: DifferentOnDisk", File.ReadAllText(movedPath));
            Assert.Equal("RenamedThing", m_Asset.name);
            Assert.False(EditorUtility.IsDirty(m_Asset));

            // Variant prefab (root comes from a PrefabInstance, no direct GameObject document):
            // RenameMainObject updates loaded root name without dirtying and leaves disk YAML untouched.
            var varGuid = Guid.NewGuid().ToString("N");
            var varPath = "Assets/RenamedVar.prefab";
            var varDisk = Path.Combine(m_Project, varPath);
            const string varYaml =
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1001 &500\nPrefabInstance:\n  m_Modification:\n    m_Modifications:\n    - target: {fileID: 100, guid: 11111111111111111111111111111111, type: 3}\n      propertyPath: m_Name\n      value: OrigVar\n      objectReference: {fileID: 0}\n";
            File.WriteAllText(varDisk, varYaml);
            File.WriteAllText(varDisk + ".meta",
                $"fileFormatVersion: 2\nguid: {varGuid}\nPrefabImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
            var varFile = new LoadedFile { Path = varPath, Guid = varGuid };
            GameObject varRoot;
            using (ObjectRegistry.AsAssets())
            {
                varRoot = new GameObject("OrigVar", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var t = (Transform)ComponentFactory.Create(typeof(Transform), varRoot, deserializing: true);
                t.IsPersistentAsset = true;
                varRoot.m_Transform = t;
                varRoot.m_Components.Add(t);
                varFile.Objects[100] = varRoot;
                varFile.Objects[101] = t;
            }
            varFile.MainObject = varRoot;
            varFile.Roots.Add(varRoot);
            m_Made.Add(varRoot);
            m_Dependents.Add(varFile);
            AssetDatabaseRuntime.AddLoaded(varFile);
            EditorUtility.ClearDirty(varRoot);
            AssetDatabase.RenameMainObject(varPath, "Assets/OrigVar.prefab");
            Assert.Equal("RenamedVar", varRoot.name);
            Assert.False(EditorUtility.IsDirty(varRoot));
            Assert.Equal(varYaml, File.ReadAllText(varDisk));

            // Variant prefab WITH m_AddedGameObjects child (whose m_Father is a stripped Transform):
            // RenameMainObject must NOT corrupt the added child's m_Name on disk.
            var varAddedGuid = Guid.NewGuid().ToString("N");
            var varAddedPath = "Assets/RenamedAddedVar.prefab";
            var varAddedDisk = Path.Combine(m_Project, varAddedPath);
            const string varAddedYaml =
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"
                + "--- !u!1 &150584435658824689\nGameObject:\n  m_Name: Extra\n"
                + "--- !u!4 &8603067573836771030\nTransform:\n  m_GameObject: {fileID: 150584435658824689}\n  m_Father: {fileID: 4869037490772719495}\n"
                + "--- !u!1001 &5378915781794108824\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {fileID: 0}\n    m_Modifications:\n    - target: {fileID: 100, guid: 11111111111111111111111111111111, type: 3}\n      propertyPath: m_Name\n      value: OuterVariant\n      objectReference: {fileID: 0}\n    m_AddedGameObjects:\n    - targetCorrespondingSourceObject: {fileID: 200, guid: 11111111111111111111111111111111, type: 3}\n      insertIndex: -1\n      addedObject: {fileID: 8603067573836771030}\n"
                + "--- !u!4 &4869037490772719495 stripped\nTransform:\n  m_PrefabInstance: {fileID: 5378915781794108824}\n";
            File.WriteAllText(varAddedDisk, varAddedYaml);
            File.WriteAllText(varAddedDisk + ".meta",
                $"fileFormatVersion: 2\nguid: {varAddedGuid}\nPrefabImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
            AssetDatabase.RenameMainObject(varAddedPath, "Assets/OuterVariant.prefab");
            Assert.Equal(varAddedYaml, File.ReadAllText(varAddedDisk));

            // Plain prefab with a nested PrefabInstance that has an m_AddedGameObjects child
            // appearing BEFORE the real root in YAML document order: RenameMainObject rewrites
            // only the real root's m_Name and leaves the added child's m_Name intact.
            var plainAddedGuid = Guid.NewGuid().ToString("N");
            var plainAddedPath = "Assets/RenamedOuter.prefab";
            var plainAddedDisk = Path.Combine(m_Project, plainAddedPath);
            const string plainAddedYaml =
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"
                + "--- !u!1 &691620144932554769\nGameObject:\n  m_Name: Hat\n"
                + "--- !u!4 &4283853422280558029\nTransform:\n  m_GameObject: {fileID: 691620144932554769}\n  m_Father: {fileID: 5501099740160324644}\n"
                + "--- !u!1 &5728403644173197432\nGameObject:\n  m_Name: OuterValidate\n"
                + "--- !u!4 &2747430207545555218\nTransform:\n  m_GameObject: {fileID: 5728403644173197432}\n  m_Father: {fileID: 0}\n"
                + "--- !u!1001 &4643191072516766392\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {fileID: 2747430207545555218}\n    m_AddedGameObjects:\n    - targetCorrespondingSourceObject: {fileID: 300, guid: 22222222222222222222222222222222, type: 3}\n      insertIndex: -1\n      addedObject: {fileID: 4283853422280558029}\n"
                + "--- !u!4 &5501099740160324644 stripped\nTransform:\n  m_PrefabInstance: {fileID: 4643191072516766392}\n";
            File.WriteAllText(plainAddedDisk, plainAddedYaml);
            File.WriteAllText(plainAddedDisk + ".meta",
                $"fileFormatVersion: 2\nguid: {plainAddedGuid}\nPrefabImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
            AssetDatabase.RenameMainObject(plainAddedPath, "Assets/OuterValidate.prefab");
            var plainAddedAfter = File.ReadAllText(plainAddedDisk);
            Assert.Contains("  m_Name: Hat\n", plainAddedAfter);
            Assert.Contains("  m_Name: RenamedOuter\n", plainAddedAfter);
            Assert.DoesNotContain("  m_Name: OuterValidate", plainAddedAfter);

            // GUID-only .prefab.meta (no PrefabImporter: section): still treated as PrefabImporter.
            var guidOnlyGuid = Guid.NewGuid().ToString("N");
            var guidOnlyPath = "Assets/TemplateRenamed.prefab";
            var guidOnlyDisk = Path.Combine(m_Project, guidOnlyPath);
            const string guidOnlyYaml =
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"
                + "--- !u!1 &100\nGameObject:\n  m_Name: TemplateA\n"
                + "--- !u!4 &200\nTransform:\n  m_GameObject: {fileID: 100}\n  m_Father: {fileID: 0}\n";
            File.WriteAllText(guidOnlyDisk, guidOnlyYaml);
            File.WriteAllText(guidOnlyDisk + ".meta", $"fileFormatVersion: 2\nguid: {guidOnlyGuid}\n");
            var guidOnlyFile = new LoadedFile { Path = guidOnlyPath, Guid = guidOnlyGuid };
            GameObject guidOnlyRoot;
            using (ObjectRegistry.AsAssets())
            {
                guidOnlyRoot = new GameObject("Template", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var t = (Transform)ComponentFactory.Create(typeof(Transform), guidOnlyRoot, deserializing: true);
                t.IsPersistentAsset = true;
                guidOnlyRoot.m_Transform = t;
                guidOnlyRoot.m_Components.Add(t);
                guidOnlyFile.Objects[100] = guidOnlyRoot;
                guidOnlyFile.Objects[200] = t;
            }
            guidOnlyFile.MainObject = guidOnlyRoot;
            guidOnlyFile.Roots.Add(guidOnlyRoot);
            m_Made.Add(guidOnlyRoot);
            m_Dependents.Add(guidOnlyFile);
            AssetDatabaseRuntime.AddLoaded(guidOnlyFile);
            EditorUtility.ClearDirty(guidOnlyRoot);
            AssetDatabase.RenameMainObject(guidOnlyPath, "Assets/Template.prefab");
            Assert.Equal("TemplateRenamed", guidOnlyRoot.name);
            Assert.False(EditorUtility.IsDirty(guidOnlyRoot));
            Assert.Contains("  m_Name: TemplateRenamed", File.ReadAllText(guidOnlyDisk));
            Assert.DoesNotContain("  m_Name: TemplateA", File.ReadAllText(guidOnlyDisk));
        }

        [Fact]
        public void ComponentAndTransformSettersDirtyObjectsWithoutDirtyingSceneAndFlushDeferredTransformState()
        {
            // Value-change-gated vs unconditional component setters on prefab asset and scene objects.
            var bc = m_Asset.AddComponent<BoxCollider>();
            m_File.Objects[300] = bc;
            EditorUtility.ClearDirty(m_Asset);
            EditorUtility.ClearDirty(bc);
            bc.size = bc.size;
            Assert.False(EditorUtility.IsDirty(bc));
            Assert.Equal(0, EditorUtility.GetDirtyCount(bc));
            bc.size = new Vector3(2, 3, 4);
            Assert.True(EditorUtility.IsDirty(bc));
            Assert.Equal(1, EditorUtility.GetDirtyCount(bc));
            Assert.False(EditorUtility.IsDirty(m_Asset));
            bc.size = new Vector3(2, 3, 4);
            Assert.Equal(1, EditorUtility.GetDirtyCount(bc));
            bc.size = new Vector3(4, 5, 6);
            Assert.Equal(2, EditorUtility.GetDirtyCount(bc));

            var light = m_Asset.AddComponent<Light>();
            EditorUtility.ClearDirty(light);
            light.intensity = light.intensity;
            Assert.True(EditorUtility.IsDirty(light));
            Assert.Equal(1, EditorUtility.GetDirtyCount(light));

            // Quiet scope suppresses component and Transform dirtying.
            EditorUtility.ClearDirty(bc);
            EditorUtility.ClearDirty(m_Asset.transform);
            using (PrefabRecordTiming.QuietScope.Begin())
            {
                bc.size = new Vector3(9, 9, 9);
                m_Asset.transform.localPosition = new Vector3(1, 2, 3);
            }
            Assert.False(EditorUtility.IsDirty(bc));
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(m_Asset.transform));

            // Transform deferred dirtying: same value stays clean, diff queues pending, GetDirtyCount(other)
            // does not flush tr, GetDirtyCount(tr.GetInstanceID()) flushes tr, ClearDirty cancels pending.
            var other = new GameObject("Other");
            m_Made.Add(other);
            var tr = m_Asset.transform;
            EditorUtility.ClearDirty(tr);
            tr.localPosition = tr.localPosition;
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(tr));

            tr.localPosition = new Vector3(10, 20, 30);
            Assert.False(EditorUtility.IsDirty(tr));
            _ = EditorUtility.GetDirtyCount(other);
            Assert.False(EditorUtility.IsDirty(tr));
            Assert.Equal(1, EditorUtility.GetDirtyCount(tr.GetInstanceID()));
            Assert.True(EditorUtility.IsDirty(tr));

            EditorUtility.ClearDirty(tr);
            tr.localPosition = new Vector3(40, 50, 60);
            Assert.False(EditorUtility.IsDirty(tr));
            EditorUtility.ClearDirty(tr);
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(tr));

            // LoadCallbacks suppresses pending Transform dirtying created during asset load callbacks.
            EditorUtility.ClearDirty(tr);
            EditorUtility.LoadCallbacks(new Object[] { m_Asset, tr }, () => tr.localPosition = new Vector3(70, 80, 90));
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(tr));

            // Clean scene control: setters dirty the object without marking Scene.isDirty.
            var scene = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                UnityEditor.SceneManagement.NewSceneSetup.EmptyScene,
                UnityEditor.SceneManagement.NewSceneMode.Single);
            var sceneGo = new GameObject("SceneObj");
            m_Made.Add(sceneGo);
            var sceneBc = sceneGo.AddComponent<BoxCollider>();
            scene.Data.IsDirty = false;
            EditorUtility.ClearDirty(sceneBc);
            EditorUtility.ClearDirty(sceneGo.transform);
            sceneBc.size = new Vector3(5, 6, 7);
            Assert.True(EditorUtility.IsDirty(sceneBc));
            Assert.False(scene.isDirty);
            sceneGo.transform.localPosition = new Vector3(3, 4, 5);
            Assert.False(EditorUtility.IsDirty(sceneGo.transform));
            Transform.FlushAllPendingDirty();
            Assert.True(EditorUtility.IsDirty(sceneGo.transform));
            Assert.False(scene.isDirty);

            // RectTransform: anchoredPosition (+2), offsetMin/Max (+3), SetInsetAndSizeFromParentEdge (+5),
            // anchoredPosition3D Z-only deferred, localPosition same-value after anchoredPosition stays clean.
            var uiGo = new GameObject("UiObj");
            m_Made.Add(uiGo);
            uiGo.transform.localPosition = new Vector3(1, 2, 3);
            var rt = uiGo.AddComponent<RectTransform>();
            // ReplaceTransform must not leave pending dirty on the new RectTransform.
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(rt));

            EditorUtility.ClearDirty(rt);
            rt.anchoredPosition = new Vector2(10, 20);
            Assert.Equal(2, EditorUtility.GetDirtyCount(rt));
            EditorUtility.ClearDirty(rt);
            rt.localPosition = rt.localPosition;
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(rt));

            rt.anchoredPosition3D = new Vector3(10, 20, 9);
            Assert.False(EditorUtility.IsDirty(rt));
            Transform.FlushAllPendingDirty();
            Assert.True(EditorUtility.IsDirty(rt));

            EditorUtility.ClearDirty(rt);
            rt.offsetMin = new Vector2(15, 25);
            Assert.Equal(3, EditorUtility.GetDirtyCount(rt));
            EditorUtility.ClearDirty(rt);
            rt.offsetMax = new Vector2(85, 95);
            Assert.Equal(3, EditorUtility.GetDirtyCount(rt));
            EditorUtility.ClearDirty(rt);
            rt.SetInsetAndSizeFromParentEdge(RectTransform.Edge.Left, 12, 80);
            EditorUtility.ClearDirty(rt);
            rt.SetInsetAndSizeFromParentEdge(RectTransform.Edge.Right, 14, 90);
            Assert.Equal(5, EditorUtility.GetDirtyCount(rt));

            // Instantiate(prefab, pos, rot) does not queue pending Transform dirtying.
            var clone = Object.Instantiate(m_Asset, new Vector3(4, 5, 6), Quaternion.identity);
            m_Made.Add(clone);
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(clone.transform));

            // CanvasSystem.DriveRootRect does not dirty a root Canvas's RectTransform.
            var canvasGo = new GameObject("RootCanvas");
            m_Made.Add(canvasGo);
            var canvasRt = canvasGo.AddComponent<RectTransform>();
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            EditorUtility.ClearDirty(canvasRt);
            CanvasSystem.MarkLayoutDirty(canvas);
            Assert.False(EditorUtility.IsDirty(canvasRt));
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(canvasRt));

            // Destroying a moved/dirty object clears its pending dirty and dirty-table entries.
            var doomed = new GameObject("Doomed");
            var doomedBc = doomed.AddComponent<BoxCollider>();
            int doomedTrId = doomed.transform.GetInstanceID();
            int doomedBcId = doomedBc.GetInstanceID();
            doomedBc.size = new Vector3(9, 9, 9);
            doomed.transform.localPosition = new Vector3(1, 1, 1);
            Assert.True(EditorUtility.IsDirty(doomedBcId));
            Object.DestroyImmediate(doomed);
            Assert.False(EditorUtility.IsDirty(doomedBcId));
            Assert.Equal(0, EditorUtility.GetDirtyCount(doomedBcId));
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(doomedTrId));

            // Muted SessionImports write does not leak bytes-changed state to a later unchanged write.
            var mutedFile = Path.Combine(m_Project, "Assets", "Muted.txt");
            var unchangedFile = Path.Combine(m_Project, "Assets", "Unchanged.txt");
            File.WriteAllText(unchangedFile, "same");
            var reported = new List<string>();
            using (SessionImports.ReportsForTests((imp, _, _, _) => reported.AddRange(imp)))
            {
                using (SessionImports.Muted()) SceneFiles.WriteFile(mutedFile, "changed-while-muted");
                EditorUtility.ClearDirty(tr);
                tr.localPosition = new Vector3(99, 98, 97);
                Assert.False(EditorUtility.IsDirty(tr));
                SceneFiles.WriteFile(unchangedFile, "same");
                Assert.False(EditorUtility.IsDirty(tr));
            }
            EditorUtility.ClearDirty(tr);

            // R2 finding 2: RectTransform.SetLocalPositionAndRotation with rotation-only change queues deferred dirty.
            EditorUtility.ClearDirty(rt);
            rt.SetLocalPositionAndRotation(rt.localPosition, Quaternion.Euler(0f, 0f, 45f));
            Assert.False(EditorUtility.IsDirty(rt));
            Transform.FlushAllPendingDirty();
            Assert.True(EditorUtility.IsDirty(rt));

            // R2 finding 3: parented RectTransform with non-zero AnchorReference round-trips same localPosition cleanly.
            var parentUiGo = new GameObject("ParentUi");
            m_Made.Add(parentUiGo);
            var parentRt = parentUiGo.AddComponent<RectTransform>();
            parentRt.sizeDelta = new Vector2(200f, 200f);
            parentRt.pivot = new Vector2(0.5f, 0.5f);
            var childUiGo = new GameObject("ChildUi");
            m_Made.Add(childUiGo);
            var childRt = childUiGo.AddComponent<RectTransform>();
            childRt.SetParent(parentRt, false);
            childRt.anchorMin = new Vector2(1f, 0.5f);
            childRt.anchorMax = new Vector2(1f, 0.5f);
            childRt.anchoredPosition = new Vector2(0.1f, 0f);
            EditorUtility.ClearDirty(childRt);
            childRt.localPosition = childRt.localPosition;
            Assert.Equal(0.1f, childRt.anchoredPosition.x);
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(childRt));
            childRt.anchoredPosition3D = childRt.anchoredPosition3D;
            Assert.Equal(0.1f, childRt.anchoredPosition.x);
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(childRt));

            // R2 finding 4 + R3 finding 1 & 2: SerializedObject.ApplyModifiedProperties and WriteEachTarget
            // dirty once without pending Transform dirty, and ApplyModifiedProperties preserves Transform
            // m_ChangeStamp so a subsequent direct localPosition write in the same update still reports
            // the applied pose in GetPropertyModifications.
            EditorUtility.ClearDirty(bc);
            using (var soBc = new SerializedObject(bc))
            {
                soBc.FindProperty("m_Size").vector3Value = new Vector3(11f, 12f, 13f);
                soBc.FindProperty("m_Center").vector3Value = new Vector3(1f, 2f, 3f);
                soBc.ApplyModifiedProperties();
            }
            Assert.Equal(1, EditorUtility.GetDirtyCount(bc));
            EditorUtility.ClearDirty(tr);
            using (var soTr = new SerializedObject(tr))
            {
                soTr.FindProperty("m_LocalPosition").vector3Value = new Vector3(21f, 22f, 23f);
                soTr.ApplyModifiedProperties();
            }
            Assert.Equal(1, EditorUtility.GetDirtyCount(tr));
            Transform.FlushAllPendingDirty();
            Assert.Equal(1, EditorUtility.GetDirtyCount(tr));

            // R3 finding 1 regression: ApplyModifiedProperties() on fresh prefab-instance Transform
            // followed by direct localPosition write in the same update preserves recorded pose (4,0,0).
            bool wasPlaying = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            try
            {
                var prefInst = (GameObject)PrefabUtility.InstantiatePrefab(m_Asset);
                m_Made.Add(prefInst);
                var prefInstTr = prefInst.transform;
                prefInstTr.m_ChangeStamp = 0;
                prefInstTr.m_HasTakenPose = false;
                using (var soInstTr = new SerializedObject(prefInstTr))
                {
                    soInstTr.FindProperty("m_LocalPosition.x").floatValue = 4f;
                    soInstTr.ApplyModifiedProperties();
                }
                prefInstTr.localPosition = new Vector3(9f, 0f, 0f);
                var modsAfterDirect = PrefabUtility.GetPropertyModifications(prefInst);
                Assert.Contains(modsAfterDirect, m => m.propertyPath == "m_LocalPosition.x" && m.value == "4");
            }
            finally { EditorSession.IsPlaying = wasPlaying; }

            // R3 finding 2 regression: multi-target WriteEachTarget (doubleValues) dirties once and leaves no pending Transform dirty.
            var multiA = new GameObject("MultiA");
            var multiB = new GameObject("MultiB");
            m_Made.Add(multiA);
            m_Made.Add(multiB);
            var multiBcA = multiA.AddComponent<BoxCollider>();
            var multiBcB = multiB.AddComponent<BoxCollider>();
            EditorUtility.ClearDirty(multiBcA);
            EditorUtility.ClearDirty(multiBcB);
            using (var soMultiBc = new SerializedObject(new Object[] { multiBcA, multiBcB }))
                soMultiBc.FindProperty("m_Size.x").allDoubleValues = new[] { 3.0, 4.0 };
            Assert.Equal(1, EditorUtility.GetDirtyCount(multiBcA));
            Assert.Equal(1, EditorUtility.GetDirtyCount(multiBcB));
            EditorUtility.ClearDirty(multiA.transform);
            EditorUtility.ClearDirty(multiB.transform);
            using (var soMultiTr = new SerializedObject(new Object[] { multiA.transform, multiB.transform }))
                soMultiTr.FindProperty("m_LocalPosition.x").allDoubleValues = new[] { 5.0, 6.0 };
            Assert.Equal(1, EditorUtility.GetDirtyCount(multiA.transform));
            Assert.Equal(1, EditorUtility.GetDirtyCount(multiB.transform));
            Transform.FlushAllPendingDirty();
            Assert.Equal(1, EditorUtility.GetDirtyCount(multiA.transform));
            Assert.Equal(1, EditorUtility.GetDirtyCount(multiB.transform));

            // R4 finding 1 regression: Undo.PerformUndo via WriteRoot and ObjectState.Restore does not
            // leak per-field native setter dirtying or pending Transform dirtying.
            Undo.ClearAll();
            var undoGo = new GameObject("UndoGo");
            m_Made.Add(undoGo);
            var undoBc = undoGo.AddComponent<BoxCollider>();
            Undo.IncrementCurrentGroup();
            using (var soUndoBc = new SerializedObject(undoBc))
            {
                soUndoBc.FindProperty("m_Size").vector3Value = new Vector3(7f, 8f, 9f);
                soUndoBc.FindProperty("m_Center").vector3Value = new Vector3(1f, 2f, 3f);
                soUndoBc.ApplyModifiedProperties();
            }
            EditorUtility.ClearDirty(undoBc);
            Undo.PerformUndo();
            Assert.Equal(0, EditorUtility.GetDirtyCount(undoBc));

            Undo.IncrementCurrentGroup();
            using (var soUndoTr = new SerializedObject(undoGo.transform))
            {
                soUndoTr.FindProperty("m_LocalPosition").vector3Value = new Vector3(10f, 11f, 12f);
                soUndoTr.ApplyModifiedProperties();
            }
            EditorUtility.ClearDirty(undoGo.transform);
            Undo.PerformUndo();
            Assert.Equal(0, EditorUtility.GetDirtyCount(undoGo.transform));
            Transform.FlushAllPendingDirty();
            Assert.Equal(0, EditorUtility.GetDirtyCount(undoGo.transform));

            Undo.IncrementCurrentGroup();
            Undo.RecordObject(undoGo, "Rename");
            undoGo.name = "RenamedUndoGo";
            Undo.FlushUndoRecordObjects();
            EditorUtility.ClearDirty(undoGo);
            Undo.PerformUndo();
            Assert.Equal(0, EditorUtility.GetDirtyCount(undoGo));

            // R5 finding 1 regression: Undo.SetTransformParent undo/redo does not dirty child or parents.
            var p1 = new GameObject("UndoParent1");
            var p2 = new GameObject("UndoParent2");
            var pc = new GameObject("UndoChild");
            m_Made.Add(p1);
            m_Made.Add(p2);
            m_Made.Add(pc);
            pc.transform.SetParent(p1.transform, false);
            Undo.IncrementCurrentGroup();
            Undo.SetTransformParent(pc.transform, p2.transform, "Reparent");
            EditorUtility.ClearDirty(pc.transform);
            EditorUtility.ClearDirty(p1.transform);
            EditorUtility.ClearDirty(p2.transform);
            Undo.PerformUndo();
            Assert.Equal(0, EditorUtility.GetDirtyCount(pc.transform));
            Assert.Equal(0, EditorUtility.GetDirtyCount(p1.transform));
            Assert.Equal(0, EditorUtility.GetDirtyCount(p2.transform));
            Undo.PerformRedo();
            Assert.Equal(0, EditorUtility.GetDirtyCount(pc.transform));
            Assert.Equal(0, EditorUtility.GetDirtyCount(p1.transform));
            Assert.Equal(0, EditorUtility.GetDirtyCount(p2.transform));
            Transform.FlushAllPendingDirty();
            Assert.Equal(0, EditorUtility.GetDirtyCount(pc.transform));

            // EditorJsonUtility.FromJsonOverwrite does not leak native setter dirtying.
            var jsonGo = new GameObject("JsonGo");
            m_Made.Add(jsonGo);
            var jsonBc = jsonGo.AddComponent<BoxCollider>();
            string bcJson = EditorJsonUtility.ToJson(jsonBc);
            jsonBc.size = new Vector3(4f, 5f, 6f);
            EditorUtility.ClearDirty(jsonBc);
            EditorJsonUtility.FromJsonOverwrite(bcJson, jsonBc);
            Assert.Equal(0, EditorUtility.GetDirtyCount(jsonBc));
            Undo.ClearAll();

            // R2 finding 5 + R3 finding 3: AnimationMode Start->SampleAnimationClip->StopAnimationMode
            // leaves GameObject, Renderer, and Transform clean throughout (no masking ClearDirty between).
            var animGo = new GameObject("AnimObj");
            m_Made.Add(animGo);
            var animMr = animGo.AddComponent<MeshRenderer>();
            var clip = new AnimationClip();
            m_Made.Add(clip);
            clip.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Constant(0f, 1f, 5f));
            clip.SetCurve("", typeof(GameObject), "m_IsActive", AnimationCurve.Constant(0f, 1f, 0f));
            clip.SetCurve("", typeof(MeshRenderer), "m_Enabled", AnimationCurve.Constant(0f, 1f, 0f));
            EditorUtility.ClearDirty(animGo);
            EditorUtility.ClearDirty(animMr);
            EditorUtility.ClearDirty(animGo.transform);
            AnimationMode.StartAnimationMode();
            AnimationMode.SampleAnimationClip(animGo, clip, 0.5f);
            Assert.False(EditorUtility.IsDirty(animGo));
            Assert.False(EditorUtility.IsDirty(animMr));
            Assert.False(EditorUtility.IsDirty(animGo.transform));
            AnimationMode.StopAnimationMode();
            Assert.False(EditorUtility.IsDirty(animGo));
            Assert.False(EditorUtility.IsDirty(animMr));
            Assert.False(EditorUtility.IsDirty(animGo.transform));
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(animGo.transform));

            // R2 finding 1: ObjectGraphBuilder.Build with Optimize Game Objects leaves loaded transforms clean.
            var optDocs = Unbound.Tests.UnityYaml.Parse("""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1 &10
                GameObject:
                  m_Name: OptRoot
                  m_Component:
                  - component: {fileID: 11}
                  - component: {fileID: 12}
                  m_IsActive: 1
                --- !u!4 &11
                Transform:
                  m_GameObject: {fileID: 10}
                  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}
                  m_LocalPosition: {x: 0, y: 0, z: 0}
                  m_LocalScale: {x: 1, y: 1, z: 1}
                  m_Children:
                  - {fileID: 21}
                  m_Father: {fileID: 0}
                --- !u!95 &12
                Animator:
                  m_GameObject: {fileID: 10}
                  m_Enabled: 1
                  m_OptimizeGameObjects: 1
                  m_ExtraExposedTransformPaths:
                  - BoneA/BoneB
                --- !u!1 &20
                GameObject:
                  m_Name: BoneA
                  m_Component:
                  - component: {fileID: 21}
                  m_IsActive: 1
                --- !u!4 &21
                Transform:
                  m_GameObject: {fileID: 20}
                  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}
                  m_LocalPosition: {x: 1, y: 2, z: 3}
                  m_LocalScale: {x: 1, y: 1, z: 1}
                  m_Children:
                  - {fileID: 31}
                  m_Father: {fileID: 11}
                --- !u!1 &30
                GameObject:
                  m_Name: BoneB
                  m_Component:
                  - component: {fileID: 31}
                  m_IsActive: 1
                --- !u!4 &31
                Transform:
                  m_GameObject: {fileID: 30}
                  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}
                  m_LocalPosition: {x: 4, y: 5, z: 6}
                  m_LocalScale: {x: 1, y: 1, z: 1}
                  m_Children: []
                  m_Father: {fileID: 21}
                """);
            var optFile = ObjectGraphBuilder.Build(optDocs, "Assets/Opt.prefab", "optguid", ObjectGraphBuilder.Kind.PrefabAsset, null);
            var optRoot = (GameObject)optFile.MainObject;
            m_Made.Add(optRoot);
            Assert.False(EditorUtility.IsDirty(optRoot.transform));
            Assert.Equal(1, optRoot.transform.childCount);
            Assert.False(EditorUtility.IsDirty(optRoot.transform.GetChild(0)));
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(optRoot.transform));
            Assert.False(EditorUtility.IsDirty(optRoot.transform.GetChild(0)));

            // R6 finding 2: RectTransform.anchoredPosition records 1 immediate + 1 coalesced deferred dirty,
            // and AudioSource.pitch compares pre-clamp value (measured: tests/projects/prefabdirtyapi).
            var rt2Go = new GameObject("RtConsecutive", typeof(RectTransform));
            m_Made.Add(rt2Go);
            var rt2 = rt2Go.GetComponent<RectTransform>();
            EditorUtility.ClearDirty(rt2);
            rt2.anchoredPosition = new Vector2(10f, 20f);
            rt2.anchoredPosition = new Vector2(30f, 40f);
            Assert.Equal(3, EditorUtility.GetDirtyCount(rt2));
            EditorUtility.ClearDirty(rt2);
            rt2.anchoredPosition3D = new Vector3(50f, 60f, 7f);
            Assert.Equal(2, EditorUtility.GetDirtyCount(rt2));
            var aud2 = rt2Go.AddComponent<AudioSource>();
            aud2.pitch = 3f;
            EditorUtility.ClearDirty(aud2);
            aud2.pitch = 5f;
            Assert.True(EditorUtility.IsDirty(aud2));
            Assert.Equal(3f, aud2.pitch);
        }

        struct ParallelMoveJob : UnityEngine.Jobs.IJobParallelForTransform
        {
            public void Execute(int index, UnityEngine.Jobs.TransformAccess transform)
            {
                transform.localPosition = new Vector3(index + 1f, 2f, 3f);
                transform.localRotation = Quaternion.Euler(0f, index % 90, 0f);
                transform.localScale = new Vector3(1f, 1.5f, 1f);
            }
        }

        /// <summary>R6 finding 1: concurrent IJobParallelForTransform worker writes across independent
        /// root hierarchies safely enqueue deferred Transform dirtying without corrupting the queue.</summary>
        [Fact]
        public void ParallelTransformJobsQueuePendingDirtySafely()
        {
            const int count = 64;
            var transforms = new Transform[count];
            for (int i = 0; i < count; i++)
            {
                var go = new GameObject("ParTr_" + i);
                m_Made.Add(go);
                transforms[i] = go.transform;
                EditorUtility.ClearDirty(transforms[i]);
            }
            using (var access = new UnityEngine.Jobs.TransformAccessArray(transforms, desiredJobCount: 8))
                UnityEngine.Jobs.IJobParallelForTransformExtensions.Schedule(new ParallelMoveJob(), access).Complete();
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(new Vector3(i + 1f, 2f, 3f), transforms[i].localPosition);
                Assert.False(EditorUtility.IsDirty(transforms[i]));
            }
            Transform.FlushAllPendingDirty();
            for (int i = 0; i < count; i++)
                Assert.Equal(1, EditorUtility.GetDirtyCount(transforms[i]));
        }

        /// <summary>Q622 Batch D4: ApplyReloadedFile preserves file-id-matched identities, reverts
        /// unsaved edits and added components, propagates added/removed children, remaps
        /// ConflictDroppedSources owners to kept GameObjects, clears dirty flags and stale refusal,
        /// and refuses cleanly when the root Transform type changed.</summary>
        [Fact]
        public void ApplyReloadedFilePreservesIdentityRemapsLinksAndClearsStaleRefusal()
        {
            var (depFile, depRoot) = Dependent(NewDependentFile("ReloadDep"), m_File, m_Asset, null, 7100);
            Loaded(depFile);
            int rootId = depRoot.GetInstanceID();
            var oldHolder = depRoot.GetComponent<PrefabTestHolder>();
            int holderId = oldHolder.GetInstanceID();
            var oldChild = depRoot.transform.GetChild(0).gameObject;

            // Unsaved edits + added component + stale mark on dependent.
            depRoot.transform.localPosition = new Vector3(12f, 0f, 0f);
            oldHolder.count = 999;
            var unsavedComp = depRoot.AddComponent<SphereCollider>();
            EditorUtility.SetDirty(depRoot);
            PrefabAssets.MarkStaleForTests(depFile, AssetPath, incomplete: true);
            Assert.NotNull(PrefabAssets.Refusal(depFile));

            // Build a fresh expansion matching depFile's fileIds for root/transform/holder,
            // dropping the old child, adding a new Extra child, and carrying ConflictDroppedSources.
            long rootFid = PrefabAssets.IdOf(depFile, depRoot);
            long trFid = PrefabAssets.IdOf(depFile, depRoot.transform);
            long holderFid = PrefabAssets.IdOf(depFile, oldHolder);
            var fresh = new LoadedFile { Path = depFile.Path, Guid = depFile.Guid };
            GameObject freshRoot;
            PrefabTestHolder freshHolder;
            GameObject freshExtra;
            using (ObjectRegistry.AsAssets())
            {
                freshRoot = new GameObject("ReloadDep", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var ftr = (Transform)ComponentFactory.Create(typeof(Transform), freshRoot, deserializing: true);
                ftr.IsPersistentAsset = true;
                freshRoot.m_Transform = ftr;
                freshRoot.m_Components.Add(ftr);
                freshHolder = (PrefabTestHolder)ComponentFactory.Create(typeof(PrefabTestHolder), freshRoot, deserializing: true);
                freshHolder.IsPersistentAsset = true;
                freshHolder.count = 77;
                freshRoot.m_Components.Add(freshHolder);

                freshExtra = new GameObject("Extra", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var extr = (Transform)ComponentFactory.Create(typeof(Transform), freshExtra, deserializing: true);
                extr.IsPersistentAsset = true;
                freshExtra.m_Transform = extr;
                freshExtra.m_Components.Add(extr);
                extr.SetParentRaw(ftr);
            }
            var freshInst = new PrefabInstanceData
            {
                FileId = 7100,
                SourceGuid = m_File.Guid,
                InAsset = true,
                ConflictDroppedSources = new HashSet<(GameObject, long)> { (freshRoot, 12345) },
            };
            PrefabLinks.Set(freshRoot, new PrefabLink { SourceGuid = m_File.Guid, SourceFileId = 100, Instance = freshInst });
            PrefabLinks.Set(freshRoot.transform, new PrefabLink { SourceGuid = m_File.Guid, SourceFileId = 101, Instance = freshInst });
            PrefabLinks.Set(freshHolder, new PrefabLink { SourceGuid = m_File.Guid, SourceFileId = 102, Instance = freshInst });
            fresh.MainObject = freshRoot;
            fresh.Roots.Add(freshRoot);
            fresh.Objects[rootFid] = freshRoot;
            fresh.Objects[trFid] = freshRoot.transform;
            fresh.Objects[holderFid] = freshHolder;
            fresh.Objects[9001] = freshExtra;
            fresh.Objects[9002] = freshExtra.transform;

            try
            {
                Assert.True(PrefabAssets.ApplyReloadedFile(depFile, fresh));
            }
            finally
            {
                Object.DestroyImmediate(freshRoot, true);
            }

            Assert.Equal(rootId, depRoot.GetInstanceID());
            Assert.Equal(holderId, depRoot.GetComponent<PrefabTestHolder>().GetInstanceID());
            Assert.Equal(Vector3.zero, depRoot.transform.localPosition);
            Assert.Equal(77, depRoot.GetComponent<PrefabTestHolder>().count);
            Assert.True(unsavedComp == null);
            Assert.True(oldChild == null);
            Assert.NotNull(depRoot.transform.Find("Extra"));
            Assert.False(EditorUtility.IsDirty(depRoot));
            Assert.False(EditorUtility.IsDirty(depRoot.transform));
            Assert.Null(PrefabAssets.Refusal(depFile));
            var linkAfter = PrefabLinks.Of(depRoot);
            Assert.NotNull(linkAfter?.Instance?.ConflictDroppedSources);
            Assert.Contains((depRoot, 12345L), linkAfter.Instance.ConflictDroppedSources);
            Assert.DoesNotContain(linkAfter.Instance.ConflictDroppedSources, e => e.Owner == null || e.Owner.m_Destroyed);
            Assert.Same(depRoot.transform.Find("Extra").gameObject, AssetDatabaseRuntime.Load(depFile.Guid, 9001, typeof(GameObject)));

            // Refusal control: root transform type mismatch (Transform vs RectTransform) returns false without mutating.
            var mismatch = new LoadedFile { Path = depFile.Path, Guid = depFile.Guid };
            GameObject rectRoot;
            using (ObjectRegistry.AsAssets())
            {
                rectRoot = new GameObject("ReloadDep", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var rtr = (RectTransform)ComponentFactory.Create(typeof(RectTransform), rectRoot, deserializing: true);
                rtr.IsPersistentAsset = true;
                rectRoot.m_Transform = rtr;
                rectRoot.m_Components.Add(rtr);
            }
            mismatch.MainObject = rectRoot;
            mismatch.Objects[rootFid] = rectRoot;
            mismatch.Objects[trFid] = rectRoot.transform;
            try
            {
                Assert.False(PrefabAssets.ApplyReloadedFile(depFile, mismatch));
            }
            finally
            {
                Object.DestroyImmediate(rectRoot, true);
            }
        }

        /// <summary>R1 findings #1, #3, #5 regressions: ApplyReloadedFile copies non-Writable engine
        /// components (AudioSource) via CopyFrom + enabled for both kept and newly added components,
        /// preserves HideFlags and PostprocessAnswer, and preserves InstanceID when a child is
        /// reparented from an earlier sibling A(0) to a later sibling B(1).</summary>
        [Fact]
        public void ApplyReloadedFileCopiesNonWritableComponentsAndPreservesReparentedChildIdentity()
        {
            var (depFile, depRoot) = Dependent(NewDependentFile("ReloadAudioReparent"), m_File, m_Asset, null, 7200);
            Loaded(depFile);
            long rootFid = PrefabAssets.IdOf(depFile, depRoot);
            long trFid = PrefabAssets.IdOf(depFile, depRoot.transform);
            long holderFid = PrefabAssets.IdOf(depFile, depRoot.GetComponent<PrefabTestHolder>());

            // Add existing AudioReverbZone (non-Writable engine component with CopyFrom), OffMeshLink (ReadSerialized without CopyFrom),
            // and A(0)->MoveX, B(1) hierarchy.
            AudioReverbZone depZone;
            UnityEngine.AI.OffMeshLink depLink;
            GameObject depA, depB, depMoveX;
            using (ObjectRegistry.AsAssets())
            {
                depZone = (AudioReverbZone)ComponentFactory.Create(typeof(AudioReverbZone), depRoot, deserializing: true);
                depZone.IsPersistentAsset = true;
                depZone.m_MinDistance = 12.5f; // unsaved edit (disk value is 5f)
                depZone.m_MaxDistance = 40f;
                depZone.m_DecayTime = 3.5f;
                depZone.m_Enabled = false;
                depRoot.m_Components.Add(depZone);

                depLink = (UnityEngine.AI.OffMeshLink)ComponentFactory.Create(typeof(UnityEngine.AI.OffMeshLink), depRoot, deserializing: true);
                depLink.IsPersistentAsset = true;
                depRoot.m_Components.Add(depLink);

                depA = new GameObject("A", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var trA = (Transform)ComponentFactory.Create(typeof(Transform), depA, deserializing: true);
                trA.IsPersistentAsset = true;
                depA.m_Transform = trA; depA.m_Components.Add(trA);
                trA.SetParentRaw(depRoot.transform);

                depMoveX = new GameObject("MoveX", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var trX = (Transform)ComponentFactory.Create(typeof(Transform), depMoveX, deserializing: true);
                trX.IsPersistentAsset = true;
                depMoveX.m_Transform = trX; depMoveX.m_Components.Add(trX);
                trX.SetParentRaw(trA);

                depB = new GameObject("B", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var trB = (Transform)ComponentFactory.Create(typeof(Transform), depB, deserializing: true);
                trB.IsPersistentAsset = true;
                depB.m_Transform = trB; depB.m_Components.Add(trB);
                trB.SetParentRaw(depRoot.transform);
            }
            depFile.Objects[8001] = depZone;
            depFile.Objects[8011] = depLink;
            depFile.Objects[8002] = depA; depFile.Objects[8003] = depA.transform;
            depFile.Objects[8004] = depMoveX; depFile.Objects[8005] = depMoveX.transform;
            depFile.Objects[8006] = depB; depFile.Objects[8007] = depB.transform;
            int zoneId = depZone.GetInstanceID();
            int moveXId = depMoveX.GetInstanceID();

            // Fresh expansion: AudioReverbZone reverted (minDistance=5, maxDistance=25, decayTime=1.8, enabled=true),
            // MoveX moved from A(0) -> B(1), plus a brand-new child Sfx with AudioReverbZone (minDistance=2, maxDistance=18, decayTime=2.2)
            // and a DontSaveInEditor child with PostprocessAnswer.
            var fresh = new LoadedFile { Path = depFile.Path, Guid = depFile.Guid, PostprocessAnswer = "updated-post" };
            GameObject fRoot;
            using (ObjectRegistry.AsAssets())
            {
                fRoot = new GameObject("ReloadAudioReparent", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var fTr = (Transform)ComponentFactory.Create(typeof(Transform), fRoot, deserializing: true);
                fTr.IsPersistentAsset = true; fRoot.m_Transform = fTr; fRoot.m_Components.Add(fTr);

                var fHolder = (PrefabTestHolder)ComponentFactory.Create(typeof(PrefabTestHolder), fRoot, deserializing: true);
                fHolder.IsPersistentAsset = true; fRoot.m_Components.Add(fHolder);

                var fZone = (AudioReverbZone)ComponentFactory.Create(typeof(AudioReverbZone), fRoot, deserializing: true);
                fZone.IsPersistentAsset = true;
                fZone.m_MinDistance = 5f; fZone.m_MaxDistance = 25f; fZone.m_DecayTime = 1.8f; fZone.m_Enabled = true;
                fRoot.m_Components.Add(fZone);

                var fLink = (UnityEngine.AI.OffMeshLink)ComponentFactory.Create(typeof(UnityEngine.AI.OffMeshLink), fRoot, deserializing: true);
                fLink.IsPersistentAsset = true;
                fRoot.m_Components.Add(fLink);

                var fA = new GameObject("A", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var fTrA = (Transform)ComponentFactory.Create(typeof(Transform), fA, deserializing: true);
                fTrA.IsPersistentAsset = true; fA.m_Transform = fTrA; fA.m_Components.Add(fTrA);
                fTrA.SetParentRaw(fTr);

                var fB = new GameObject("B", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var fTrB = (Transform)ComponentFactory.Create(typeof(Transform), fB, deserializing: true);
                fTrB.IsPersistentAsset = true; fB.m_Transform = fTrB; fB.m_Components.Add(fTrB);
                fTrB.SetParentRaw(fTr);

                var fMoveX = new GameObject("MoveX", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                var fTrX = (Transform)ComponentFactory.Create(typeof(Transform), fMoveX, deserializing: true);
                fTrX.IsPersistentAsset = true; fMoveX.m_Transform = fTrX; fMoveX.m_Components.Add(fTrX);
                fTrX.SetParentRaw(fTrB);

                var fSfx = new GameObject("Sfx", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                fSfx.SetHideFlagsQuietly(HideFlags.DontSaveInEditor);
                var fTrSfx = (Transform)ComponentFactory.Create(typeof(Transform), fSfx, deserializing: true);
                fTrSfx.IsPersistentAsset = true; fSfx.m_Transform = fTrSfx; fSfx.m_Components.Add(fTrSfx);
                var fSfxZone = (AudioReverbZone)ComponentFactory.Create(typeof(AudioReverbZone), fSfx, deserializing: true);
                fSfxZone.IsPersistentAsset = true;
                fSfxZone.m_MinDistance = 2f; fSfxZone.m_MaxDistance = 18f; fSfxZone.m_DecayTime = 2.2f;
                fSfx.m_Components.Add(fSfxZone);
                fTrSfx.SetParentRaw(fTr);

                fresh.MainObject = fRoot;
                fresh.Roots.Add(fRoot);
                fresh.Objects[rootFid] = fRoot;
                fresh.Objects[trFid] = fTr;
                fresh.Objects[holderFid] = fHolder;
                fresh.Objects[8001] = fZone;
                fresh.Objects[8011] = fLink;
                fresh.Objects[8002] = fA; fresh.Objects[8003] = fTrA;
                fresh.Objects[8004] = fMoveX; fresh.Objects[8005] = fTrX;
                fresh.Objects[8006] = fB; fresh.Objects[8007] = fTrB;
                fresh.Objects[8008] = fSfx; fresh.Objects[8009] = fTrSfx; fresh.Objects[8010] = fSfxZone;
            }

            List<string> warnings;
            try
            {
                warnings = CaptureWarnings(() => Assert.True(PrefabAssets.ApplyReloadedFile(depFile, fresh)));
            }
            finally
            {
                Object.DestroyImmediate(fRoot, true);
            }
            Assert.Contains(warnings, w => w.Contains("OffMeshLink has no CopyFrom override"));

            // Kept AudioReverbZone reverted all fields + enabled while preserving InstanceID.
            Assert.Equal(zoneId, depZone.GetInstanceID());
            Assert.Equal(5f, depZone.minDistance);
            Assert.Equal(25f, depZone.maxDistance);
            Assert.Equal(1.8f, depZone.decayTime);
            Assert.True(depZone.enabled);

            // Newly propagated Sfx AudioReverbZone retained all fields and HideFlags.DontSaveInEditor.
            var sfxGo = depRoot.transform.Find("Sfx")?.gameObject;
            Assert.NotNull(sfxGo);
            Assert.Equal(HideFlags.DontSaveInEditor, sfxGo.hideFlags);
            var sfxZone = sfxGo.GetComponent<AudioReverbZone>();
            Assert.NotNull(sfxZone);
            Assert.Equal(2f, sfxZone.minDistance);
            Assert.Equal(18f, sfxZone.maxDistance);
            Assert.Equal(2.2f, sfxZone.decayTime);
            Assert.Equal("updated-post", depFile.PostprocessAnswer);

            // Reparented MoveX moved from A(0) -> B(1) without destroying or changing InstanceID.
            Assert.True(depMoveX != null);
            Assert.Equal(moveXId, depMoveX.GetInstanceID());
            Assert.Same(depB.transform, depMoveX.transform.parent);
            Assert.Null(depA.transform.Find("MoveX"));
        }

        /// <summary>R1 finding #2 regression: SaveDirty re-checks EditorUtility.IsDirty per asset
        /// inside the save loop, so an asset whose dirty flags are cleared by an earlier save in
        /// the same SaveAssets() call is skipped without being rewritten.</summary>
        [Fact]
        public void SaveAssetsSkipsAssetClearedByEarlierSaveInSameCall()
        {
            var otherFile = NewDependentFile("Z_ClearedMidSave");
            var otherRoot = new GameObject("Z_ClearedMidSave");
            m_Made.Add(otherRoot);
            otherRoot.m_IsPrefabAsset = true;
            otherRoot.IsPersistentAsset = true;
            otherRoot.transform.IsPersistentAsset = true;
            otherFile.MainObject = otherRoot;
            otherFile.Roots.Add(otherRoot);
            otherFile.Objects[1] = otherRoot;
            otherFile.Objects[2] = otherRoot.transform;
            Loaded(otherFile);
            string beforeOther = TextOf(otherFile);

            var holder = m_Asset.GetComponent<PrefabTestHolder>();
            holder.count = 61;
            EditorUtility.SetDirty(holder);
            EditorUtility.SetDirty(otherRoot);

            // Base (Assets/A_...) or hook clears otherRoot when m_Asset's scene instance updates.
            var inst = Instance();
            PrefabUtility.PrefabInstanceUpdated onUpdated = _ => EditorUtility.ClearDirty(otherRoot);
            PrefabUtility.prefabInstanceUpdated += onUpdated;
            try
            {
                AssetDatabase.SaveAssets();
            }
            finally
            {
                PrefabUtility.prefabInstanceUpdated -= onUpdated;
            }
            Assert.Contains("count: 61", FileText());
            Assert.Equal(beforeOther, TextOf(otherFile));
        }

        /// <summary>CanReloadFromDisk allows open PrefabContents sessions on measured 6000.0 (reloading
        /// the asset and merging open contents so subsequent saves succeed), while refusing both open
        /// sessions and disk reload on unmeasured release families (6000.3.0f1).</summary>
        [Fact]
        public void CanReloadFromDiskGatesOpenPrefabContentsAndUnmeasuredFamily()
        {
            var (depFile, depRoot) = Dependent(NewDependentFile("OpenContentsDep"), m_File, m_Asset, null, 7300);
            Loaded(depFile);
            string beforeDep = TextOf(depFile);

            Assert.True(PrefabAssets.CanReloadFromDisk(depFile, m_File, _ => new HashSet<string>()));

            // Unmeasured release family must not reload from disk (falls back to Refresh + refusal).
            using (TestRelease.Pin(TestRelease.Unmeasured))
                Assert.False(PrefabAssets.CanReloadFromDisk(depFile, m_File, _ => new HashSet<string>()));

            // Under unmeasured release, open LoadPrefabContents blocks disk reload so s_StaleSince stays
            // set and PrefabContents.Save refuses loudly.
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                var contentsRoot = PrefabContents.Load(depFile, depFile.Path);
                try
                {
                    var contents = PrefabContents.Of(contentsRoot);
                    Assert.False(PrefabAssets.CanReloadFromDisk(depFile, m_File, _ => new HashSet<string>()));

                    m_Asset.GetComponent<PrefabTestHolder>().count = 91;
                    Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null);
                    Assert.NotNull(PrefabAssets.Refusal(depFile));

                    contentsRoot.GetComponent<PrefabTestHolder>().count = 55;
                    var warnings = CaptureWarnings(() => Assert.False(PrefabContents.Save(contents)));
                    Assert.Contains(warnings, w => w.Contains("is not saved"));
                    Assert.Equal(beforeDep, TextOf(depFile));
                }
                finally
                {
                    PrefabContents.Unload(contentsRoot);
                }
            }
            // On measured 6000.0, open LoadPrefabContents stays reloadable and saves cleanly after base save.
            var openRoot = PrefabContents.Load(depFile, depFile.Path);
            try
            {
                Assert.True(PrefabAssets.CanReloadFromDisk(depFile, m_File, _ => new HashSet<string>()));
            }
            finally
            {
                PrefabContents.Unload(openRoot);
            }
        }

        /// <summary>R2 #3, R3 #4, R4 #1 &amp; #2 regressions: PrefabInstances.Merge reparents existing
        /// linked scene instance children in source pre-order without duplicating them or firing Awake
        /// on throwaway duplicate clones, preserves InstanceID, overrides, and sibling order across
        /// new/shrunk containers, and runs activeInHierarchy lifecycle callbacks when crossing active
        /// and inactive parents.</summary>
        [Fact]
        public void MergeReparentsExistingSceneInstanceChildWithoutDuplicating()
        {
            PrefabMergeLifecycleSpy.AwakeGameObjectIds.Clear();
            GameObject holderA, moveX, holderB;
            PrefabTestHolder moveXHolder;
            using (ObjectRegistry.AsAssets())
            {
                holderA = AssetObject("HolderA", m_Asset.transform, 300);
                moveX = AssetObject("MoveX", holderA.transform, 310);
                moveXHolder = (PrefabTestHolder)AssetComponent(moveX, typeof(PrefabTestHolder), 312);
                moveXHolder.count = 10;
                var moveXSpy = (PrefabMergeLifecycleSpy)AssetComponent(moveX, typeof(PrefabMergeLifecycleSpy), 313);
                moveXSpy.m_Enabled = true;
                AssetComponent(moveX, typeof(Rigidbody), 314);
                holderB = AssetObject("HolderB", m_Asset.transform, 320);
            }
            Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null);

            var inst = Instance();
            var data = PrefabLinks.Of(inst).Instance;
            var instMoveX = inst.transform.Find("HolderA/MoveX").gameObject;
            int instMoveXId = instMoveX.GetInstanceID();
            var spy = instMoveX.GetComponent<PrefabMergeLifecycleSpy>();
            instMoveX.GetComponent<PrefabTestHolder>().count = 88;
            PrefabUtility.RecordPrefabInstancePropertyModifications(instMoveX.GetComponent<PrefabTestHolder>());
            PrefabMergeLifecycleSpy.AwakeGameObjectIds.Clear();

            // Move 1: HolderA(0)/MoveX -> HolderB(1)/MoveX (inactive HolderB triggers OnDisable; back triggers OnEnable)
            var instHolderB = inst.transform.Find("HolderB").gameObject;
            instHolderB.SetActive(false);
            int disablesBefore = spy.disableCount;
            int enablesBefore = spy.enableCount;
            var snapshot1 = PrefabInstances.Capture(data, new ValueReferences());
            moveX.transform.SetParentRaw(holderB.transform);
            PrefabInstances.Merge(data, snapshot1);

            Assert.Null(inst.transform.Find("HolderA/MoveX"));
            var moved1 = inst.transform.Find("HolderB/MoveX")?.gameObject;
            Assert.NotNull(moved1);
            Assert.Equal(instMoveXId, moved1.GetInstanceID());
            Assert.Equal(88, moved1.GetComponent<PrefabTestHolder>().count);
            Assert.Equal(1, CountNamed(inst.transform, "MoveX"));
            Assert.False(moved1.activeInHierarchy);
            Assert.Equal(disablesBefore + 1, spy.disableCount);

            // Move 2: move MoveX into a newly added active HolderC (with a non-Writable HingeJoint
            // referencing MoveX's Rigidbody) while destroying old parent HolderB: must reactivate
            // instMoveX via OnEnable, must NOT invoke Awake on throwaway duplicate clone, and must
            // remap HolderC's HingeJoint.connectedBody to the kept instMoveX's Rigidbody (R5 #1).
            var snapshot2 = PrefabInstances.Capture(data, new ValueReferences());
            GameObject holderC;
            using (ObjectRegistry.AsAssets())
            {
                holderC = AssetObject("HolderC", m_Asset.transform, 330);
                var joint = (HingeJoint)AssetComponent(holderC, typeof(HingeJoint), 332);
                joint.connectedBody = moveX.GetComponent<Rigidbody>();
            }
            moveX.transform.SetParentRaw(holderC.transform);
            m_File.Objects.Remove(320);
            m_File.Objects.Remove(321);
            Object.DestroyImmediate(holderB, true);
            AssetDatabaseRuntime.RefreshObjects(m_File, new List<long> { 320, 321 });
            PrefabInstances.Merge(data, snapshot2);

            Assert.Null(inst.transform.Find("HolderB"));
            var moved2 = inst.transform.Find("HolderC/MoveX")?.gameObject;
            Assert.NotNull(moved2);
            Assert.Equal(instMoveXId, moved2.GetInstanceID());
            Assert.Equal(88, moved2.GetComponent<PrefabTestHolder>().count);
            Assert.Equal(1, CountNamed(inst.transform, "MoveX"));
            Assert.True(moved2.activeInHierarchy);
            Assert.Equal(enablesBefore + 1, spy.enableCount);
            Assert.Empty(PrefabMergeLifecycleSpy.AwakeGameObjectIds);
            var instJoint = inst.transform.Find("HolderC")?.GetComponent<HingeJoint>();
            Assert.NotNull(instJoint);
            Assert.Same(moved2.GetComponent<Rigidbody>(), instJoint.connectedBody);

            // Move 3 (R4 #1): new container HolderD with [Move1(0), NewMid(1), Move2(2)] where Move1/Move2
            // are existing linked children, AND existing container HolderE with [OldChild(0), KeptChild(1)]
            // where OldChild is deleted and Move1 moves after KeptChild -> exact sibling order preserved.
            GameObject move1, move2, holderE, oldChild, keptChild;
            using (ObjectRegistry.AsAssets())
            {
                move1 = AssetObject("Move1", m_Asset.transform, 340);
                move2 = AssetObject("Move2", m_Asset.transform, 342);
                holderE = AssetObject("HolderE", m_Asset.transform, 344);
                oldChild = AssetObject("OldChild", holderE.transform, 346);
                keptChild = AssetObject("KeptChild", holderE.transform, 348);
            }
            Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null);
            int instMove1Id = inst.transform.Find("Move1").gameObject.GetInstanceID();
            int instMove2Id = inst.transform.Find("Move2").gameObject.GetInstanceID();

            using (ObjectRegistry.AsAssets())
            {
                var holderD = AssetObject("HolderD", m_Asset.transform, 350);
                move1.transform.SetParentRaw(holderD.transform);
                AssetObject("NewMid", holderD.transform, 352);
                move2.transform.SetParentRaw(holderD.transform);
            }
            Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null);
            var instHolderD = inst.transform.Find("HolderD");
            Assert.NotNull(instHolderD);
            Assert.Equal(3, instHolderD.childCount);
            Assert.Equal(new[] { "Move1", "NewMid", "Move2" },
                new[] { instHolderD.GetChild(0).name, instHolderD.GetChild(1).name, instHolderD.GetChild(2).name });
            Assert.Equal(instMove1Id, instHolderD.GetChild(0).gameObject.GetInstanceID());
            Assert.Equal(instMove2Id, instHolderD.GetChild(2).gameObject.GetInstanceID());

            m_File.Objects.Remove(346);
            m_File.Objects.Remove(347);
            Object.DestroyImmediate(oldChild, true);
            move1.transform.SetParentRaw(holderE.transform);
            Assert.True(PrefabUtility.SavePrefabAsset(m_Asset) != null);
            var instHolderE = inst.transform.Find("HolderE");
            Assert.NotNull(instHolderE);
            Assert.Equal(2, instHolderE.childCount);
            Assert.Equal(new[] { "KeptChild", "Move1" },
                new[] { instHolderE.GetChild(0).name, instHolderE.GetChild(1).name });
            Assert.Equal(instMove1Id, instHolderE.GetChild(1).gameObject.GetInstanceID());

            static int CountNamed(Transform t, string name)
            {
                int n = t.gameObject.name == name ? 1 : 0;
                foreach (var c in t.m_Children) n += CountNamed(c, name);
                return n;
            }
        }

        /// <summary>R2 finding #4 &amp; R3 finding #1 regressions: SuppressLoadCallbacksScope(guid)
        /// suppresses RunPostLoadCallbacks and NotifyFileRead for the target GUID only, leaving
        /// callbacks for unrelated external assets resolved during reload intact.</summary>
        [Fact]
        public void SuppressLoadCallbacksSkipsOnValidateAndFileRead()
        {
            var spy = (PrefabValidateSpy)AssetComponent(m_Asset, typeof(PrefabValidateSpy), 350);
            var otherGuid = Guid.NewGuid().ToString("N");
            var otherGo = new GameObject("ExternalAsset");
            m_Made.Add(otherGo);
            var otherSpy = otherGo.AddComponent<PrefabValidateSpy>();
            otherSpy.validateCount = 0;
            var otherFile = new LoadedFile { Path = "Assets/External.prefab", Guid = otherGuid, MainObject = otherGo };
            otherFile.Objects[1] = otherGo;
            otherFile.Objects[2] = otherSpy;

            var fileReadGuids = new List<string>();
            Action<LoadedFile> onFileRead = f => fileReadGuids.Add(f.Guid);
            AssetDatabaseRuntime.FileRead += onFileRead;
            try
            {
                using (AssetDatabaseRuntime.SuppressLoadCallbacksScope(m_File.Guid))
                {
                    AssetDatabaseRuntime.RunPostLoadCallbacks(m_File, "prefab");
                    AssetDatabaseRuntime.NotifyFileRead(m_File);
                    AssetDatabaseRuntime.RunPostLoadCallbacks(otherFile, "prefab");
                    AssetDatabaseRuntime.NotifyFileRead(otherFile);
                }
                Assert.Equal(0, spy.validateCount);
                Assert.Equal(1, otherSpy.validateCount);
                Assert.Equal(new[] { otherGuid }, fileReadGuids);

                AssetDatabaseRuntime.RunPostLoadCallbacks(m_File, "prefab");
                AssetDatabaseRuntime.NotifyFileRead(m_File);
                Assert.Equal(1, spy.validateCount);
                Assert.Equal(new[] { otherGuid, m_File.Guid }, fileReadGuids);
            }
            finally
            {
                AssetDatabaseRuntime.FileRead -= onFileRead;
            }
        }

        /// <summary>R3 finding #2 regression: ApplyReloadedFile refuses prefabs containing embedded
        /// non-GameObject/non-Component sub-assets (existing or newly introduced in fresh) without
        /// mutating the dependent or clearing its dirty/stale state.</summary>
        [Fact]
        public void ApplyReloadedFileRefusesEmbeddedNonHierarchySubAssets()
        {
            var (depFile, depRoot) = Dependent(NewDependentFile("EmbeddedSubAssetDep"), m_File, m_Asset, null, 7400);
            Loaded(depFile);
            long rootFid = PrefabAssets.IdOf(depFile, depRoot);
            long trFid = PrefabAssets.IdOf(depFile, depRoot.transform);
            EditorUtility.SetDirty(depRoot);
            PrefabAssets.MarkStaleForTests(depFile, AssetPath);

            LoadedFile MakeFresh(Object embedded = null)
            {
                var f = new LoadedFile { Path = depFile.Path, Guid = depFile.Guid };
                using (ObjectRegistry.AsAssets())
                {
                    var fr = new GameObject("EmbeddedSubAssetDep", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                    var ftr = (Transform)ComponentFactory.Create(typeof(Transform), fr, deserializing: true);
                    ftr.IsPersistentAsset = true;
                    fr.m_Transform = ftr;
                    fr.m_Components.Add(ftr);
                    f.MainObject = fr;
                    f.Roots.Add(fr);
                    f.Objects[rootFid] = fr;
                    f.Objects[trFid] = ftr;
                    if (embedded != null) f.Objects[9500] = embedded;
                }
                return f;
            }

            // Case 1: fresh introduces a new embedded non-hierarchy sub-asset (Mesh).
            var newSub = new Mesh { name = "EmbeddedNew", IsPersistentAsset = true };
            m_Made.Add(newSub);
            var freshWithSub = MakeFresh(newSub);
            try
            {
                Assert.False(PrefabAssets.ApplyReloadedFile(depFile, freshWithSub));
            }
            finally
            {
                Object.DestroyImmediate(freshWithSub.MainObject, true);
            }
            Assert.True(EditorUtility.IsDirty(depRoot));
            Assert.NotNull(PrefabAssets.Refusal(depFile));

            // Case 2: dependent already holds an embedded non-hierarchy sub-asset.
            var existingSub = new Mesh { name = "EmbeddedExisting", IsPersistentAsset = true };
            m_Made.Add(existingSub);
            depFile.Objects[9400] = existingSub;
            var freshPlain = MakeFresh();
            try
            {
                Assert.False(PrefabAssets.ApplyReloadedFile(depFile, freshPlain));
            }
            finally
            {
                Object.DestroyImmediate(freshPlain.MainObject, true);
            }
            Assert.True(EditorUtility.IsDirty(depRoot));
            Assert.NotNull(PrefabAssets.Refusal(depFile));
        }

        /// <summary>R6 findings #1 &amp; #2 regressions: adding disabled and enabled non-Writable
        /// components (BoxCollider2D) to a prefab and merging into an active scene instance must
        /// unregister disabled components from Physics2DWorld, rebuild enabled Physics2DWorld
        /// fixtures with the copied geometry, and log a warning when a ReadSerialized component
        /// lacks CopyFrom (OffMeshLink).</summary>
        [Fact]
        public void MergeAddedNonWritableComponentsSyncPhysics2DAndWarnWithoutCopyFrom()
        {
            var inst = (GameObject)PrefabUtility.InstantiatePrefab(m_Asset);
            m_Made.Add(inst);
            inst.transform.position = Vector3.zero;
            Assert.True(inst.activeInHierarchy);
            Assert.Null(Physics2D.OverlapPoint(Vector2.zero));
            var data = PrefabLinks.Of(inst).Instance;

            // 1. Add a disabled BoxCollider2D (size = (4, 2), enabled = false): AddComponent
            // registers it initially, so Merge must run OnEngineDisable before CopyFrom and leave
            // it unregistered in Physics2DWorld.
            var snapshot1 = PrefabInstances.Capture(data, new ValueReferences());
            using (ObjectRegistry.AsAssets())
            {
                var disabledCol = (BoxCollider2D)AssetComponent(m_Asset, typeof(BoxCollider2D), 360);
                disabledCol.size = new Vector2(4f, 2f);
                disabledCol.m_Enabled = false;
            }
            AssetDatabaseRuntime.RefreshObjects(m_File, new List<long>());
            PrefabInstances.Merge(data, snapshot1);
            var colsAfterDisabled = inst.GetComponents<BoxCollider2D>();
            Assert.Single(colsAfterDisabled);
            Assert.False(colsAfterDisabled[0].enabled);
            Assert.Equal(new Vector2(4f, 2f), colsAfterDisabled[0].size);
            Assert.False(colsAfterDisabled[0].m_Registered);
            Assert.Null(Physics2D.OverlapPoint(Vector2.zero));

            // 2. Add an enabled BoxCollider2D (size = (6, 4), enabled = true): AddComponent builds
            // a default (1, 1) Box2D fixture, so Merge must disable -> CopyFrom -> re-enable to
            // rebuild the Box2D fixture at (6, 4) (overlapping (2.5, 0) outside default [-0.5, 0.5]).
            var snapshot2 = PrefabInstances.Capture(data, new ValueReferences());
            using (ObjectRegistry.AsAssets())
            {
                var enabledCol = (BoxCollider2D)AssetComponent(m_Asset, typeof(BoxCollider2D), 361);
                enabledCol.size = new Vector2(6f, 4f);
                enabledCol.m_Enabled = true;
            }
            AssetDatabaseRuntime.RefreshObjects(m_File, new List<long>());
            PrefabInstances.Merge(data, snapshot2);
            var colsAfterEnabled = inst.GetComponents<BoxCollider2D>();
            Assert.Equal(2, colsAfterEnabled.Length);
            Assert.False(colsAfterEnabled[0].m_Registered);
            Assert.True(colsAfterEnabled[1].enabled);
            Assert.Equal(new Vector2(6f, 4f), colsAfterEnabled[1].size);
            Assert.True(colsAfterEnabled[1].m_Registered);
            Assert.Same(colsAfterEnabled[1], Physics2D.OverlapPoint(new Vector2(2.5f, 0f)));

            // 3. Add a ReadSerialized component without CopyFrom (OffMeshLink): logs loud warning.
            var snapshot3 = PrefabInstances.Capture(data, new ValueReferences());
            using (ObjectRegistry.AsAssets())
                AssetComponent(m_Asset, typeof(UnityEngine.AI.OffMeshLink), 362);
            AssetDatabaseRuntime.RefreshObjects(m_File, new List<long>());
            var warnings = CaptureWarnings(() => PrefabInstances.Merge(data, snapshot3));
            Assert.Contains(warnings, w => w.Contains("OffMeshLink has no CopyFrom override"));
        }

        /// <summary>R7 finding #1 regression: merging a newly added AnchoredJoint2D (HingeJoint2D)
        /// into an active scene prefab instance whose connected Rigidbody2D is rotated 90° must
        /// reset m_ReferenceConfigured in AnchoredJoint2D.CopyFrom so OnEngineEnable recomputes
        /// referenceAngle from the remapped connected body instead of keeping 0°.</summary>
        [Fact]
        public void MergeAddedHingeJoint2DRecomputesReferenceAngleFromRemappedConnectedBody()
        {
            var inst = (GameObject)PrefabUtility.InstantiatePrefab(m_Asset);
            m_Made.Add(inst);
            inst.transform.position = Vector3.zero;
            inst.transform.rotation = Quaternion.identity;
            var instPart = inst.transform.Find("Part").gameObject;
            instPart.transform.localRotation = Quaternion.Euler(0f, 0f, 90f);
            Assert.True(inst.activeInHierarchy);
            var data = PrefabLinks.Of(inst).Instance;

            var snapshot = PrefabInstances.Capture(data, new ValueReferences());
            using (ObjectRegistry.AsAssets())
            {
                AssetComponent(m_Asset, typeof(Rigidbody2D), 370);
                var assetPartBody = (Rigidbody2D)AssetComponent(m_AssetPart, typeof(Rigidbody2D), 371);
                var assetHinge = (HingeJoint2D)AssetComponent(m_Asset, typeof(HingeJoint2D), 372);
                assetHinge.m_ConnectedBody = assetPartBody;
            }
            AssetDatabaseRuntime.RefreshObjects(m_File, new List<long>());
            PrefabInstances.Merge(data, snapshot);

            var instPartBody = instPart.GetComponent<Rigidbody2D>();
            var instHinge = inst.GetComponent<HingeJoint2D>();
            Assert.NotNull(instPartBody);
            Assert.NotNull(instHinge);
            Assert.True(instHinge.isActiveAndEnabled);
            Assert.Same(instPartBody, instHinge.connectedBody);
            Assert.InRange(instHinge.referenceAngle, 89.9f, 90.1f);
        }

        sealed class DimensionChangeSpy : MonoBehaviour
        {
            public int Count;
            public BoxCollider SideEffectTarget;
            void OnRectTransformDimensionsChange()
            {
                Count++;
                if (SideEffectTarget != null)
                    SideEffectTarget.size = new Vector3(Count + 1f, 2f, 3f);
            }
        }

        [Fact]
        public void DriveRootRectFiresPerPropertyDimensionChangesWithoutDirtyingRectTransform()
        {
            var sideGo = new GameObject("SideEffect");
            m_Made.Add(sideGo);
            var sideCol = sideGo.AddComponent<BoxCollider>();

            var canvasGo = new GameObject("RootCanvasDims");
            m_Made.Add(canvasGo);
            var canvasRt = canvasGo.AddComponent<RectTransform>();
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvasRt.pivot = new Vector2(0.25f, 0.25f);
            canvasRt.sizeDelta = new Vector2(10f, 10f);
            _ = canvasRt.rect;

            var spy = canvasGo.AddComponent<DimensionChangeSpy>();
            spy.SideEffectTarget = sideCol;
            EditorUtility.ClearDirty(canvasRt);
            EditorUtility.ClearDirty(sideCol);
            Transform.FlushAllPendingDirty();
            EditorUtility.ClearDirty(canvasRt);
            spy.Count = 0;

            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            Assert.Equal(2, spy.Count);
            Assert.False(EditorUtility.IsDirty(canvasRt));
            Transform.FlushAllPendingDirty();
            Assert.False(EditorUtility.IsDirty(canvasRt));
            Assert.True(EditorUtility.IsDirty(sideCol));

            // Idle re-drive with unchanged driven values fires no extra dimension callbacks.
            spy.Count = 0;
            CanvasSystem.MarkLayoutDirty(canvas);
            Assert.Equal(0, spy.Count);
            Assert.False(EditorUtility.IsDirty(canvasRt));
        }

        /// <summary>Structural prefab saves on 6000.0 (tests/projects/prefabstructuralsaves):
        /// variants with nested instances (ordered stripped docs), non-recursive in-session removed
        /// GameObjects + revert, missing-prefab ArgumentException vs in-session deleted Regular
        /// fallback, and cyclic nesting refusal.</summary>
        [Fact]
        public void VariantWithNestedInstanceRemovedGameObjectsMissingAndCyclicChecks()
        {
            // 1. Variant holding an added nested prefab instance: 2 PrefabInstances, stripped stand-ins
            // immediately following their own PrefabInstance, and m_AddedGameObjects entry.
            var outer = Instance();
            var inner = Instance();
            inner.transform.SetParent(outer.transform, false);
            var nestedDocs = UnityYamlText.Parse(PrefabAssets.NewPrefabText("Assets/VarWithNested.prefab", outer));
            var pis = nestedDocs.FindAll(d => d.ClassName == "PrefabInstance");
            Assert.Equal(2, pis.Count);
            long currentPi = 0;
            foreach (var d in nestedDocs)
            {
                if (d.ClassName == "PrefabInstance") currentPi = d.FileId;
                else if (d.Header.EndsWith(" stripped", StringComparison.Ordinal))
                    Assert.Equal(currentPi, SceneFiles.ParseFileId(d.Body.Get("m_PrefabInstance")));
            }
            var outerPi = pis.Find(p => p.Body.Get("m_Modification").Get("m_AddedGameObjects").Items.Count == 1);
            Assert.NotNull(outerPi);

            // 2. Removed GameObject in-session (with grandchild): non-recursive m_RemovedGameObjects,
            // HasPrefabInstanceAnyOverrides flips false -> true, and RevertPrefabInstance restores it.
            using (ObjectRegistry.AsAssets())
                AssetObject("Grand", m_AssetPart.transform, 210);
            Assert.True(PrefabAssets.Save(m_File));
            var remInst = Instance();
            Assert.False(PrefabUtility.HasPrefabInstanceAnyOverrides(remInst, false));
            Object.DestroyImmediate(remInst.transform.Find("Part").gameObject);
            Assert.True(PrefabUtility.HasPrefabInstanceAnyOverrides(remInst, false));
            var remDocs = UnityYamlText.Parse(PrefabAssets.NewPrefabText("Assets/VarRemoved.prefab", remInst));
            var remPi = Assert.Single(remDocs, d => d.ClassName == "PrefabInstance");
            var remList = remPi.Body.Get("m_Modification").Get("m_RemovedGameObjects").Items;
            var remEntry = Assert.Single(remList);
            Assert.Equal("{fileID: 200, guid: " + m_Guid + ", type: 3}", remEntry.Raw);
            PrefabUtility.RevertPrefabInstance(remInst, InteractionMode.AutomatedAction);
            Assert.NotNull(remInst.transform.Find("Part/Grand"));
            Assert.Empty(PrefabLinks.Of(remInst).Instance.RemovedGameObjectRefs);

            // 3. Missing-prefab loaded without scene backup throws ArgumentException; in-session deleted
            // live instance writes as a Regular prefab (0 PrefabInstance documents).
            var missingBackup = Instance();
            PrefabLinks.Of(missingBackup).Instance.SourceMissing = true;
            const string ExpectedMissing = "Can't save Prefab instance with missing asset and scene backup as a Prefab. You may unpack the instance and save the unpacked GameObjects as a Prefab.";
            Assert.Equal(ExpectedMissing,
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(missingBackup, "Assets/NoBackup1.prefab")).Message);
            Assert.Equal(ExpectedMissing,
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAssetAndConnect(missingBackup, "Assets/NoBackup2.prefab", InteractionMode.AutomatedAction)).Message);
            Assert.False(File.Exists(Path.Combine(m_Project, "Assets/NoBackup1.prefab")));
            Assert.False(File.Exists(Path.Combine(m_Project, "Assets/NoBackup2.prefab")));

            var deletedLive = Instance();
            PrefabLinks.Of(deletedLive).Instance.SourceGuid = Guid.NewGuid().ToString("N");
            var flatDocs = UnityYamlText.Parse(PrefabAssets.NewPrefabText("Assets/FromDeleted.prefab", deletedLive));
            Assert.DoesNotContain(flatDocs, d => d.ClassName == "PrefabInstance");
            Assert.Contains(flatDocs, d => d.ClassName == "GameObject" && d.Body.Get("m_Name").Text == "FromDeleted");

            // 4. Cyclic nesting: saving a plain hierarchy holding an instance of AssetPath over AssetPath throws.
            var cyclicWrap = new GameObject("CyclicWrap");
            m_Made.Add(cyclicWrap);
            Instance().transform.SetParent(cyclicWrap.transform, false);
            Assert.Equal("Cyclic nesting detected",
                Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(cyclicWrap, AssetPath)).Message);
        }

        /// <summary>SaveAsPrefabAssetAndConnect over an existing prefab preserves matched child fileIDs
        /// (keeping other scene instances' overrides on matched children), retains external scene
        /// references as overrides on the connected root, and emits UserAction vs AutomatedAction
        /// ObjectChangeEvents (tests/projects/prefabstructuralsaves).</summary>
        [Fact]
        public void SaveAsPrefabAssetAndConnectOverExistingPreservesOverridesAndEvents()
        {
            var other = Instance();
            other.name = "OtherInst";
            other.transform.Find("Part").GetComponent<BoxCollider>().size = new Vector3(9f, 9f, 9f);
            PrefabUtility.RecordPrefabInstancePropertyModifications(other.transform.Find("Part").GetComponent<BoxCollider>());

            var outside = new GameObject("Outside");
            m_Made.Add(outside);
            var replace = new GameObject("ReplaceRoot");
            m_Made.Add(replace);
            var repHolder = replace.AddComponent<PrefabTestHolder>();
            repHolder.count = 200;
            repHolder.link = outside.transform;
            var repPart = new GameObject("Part");
            repPart.transform.SetParent(replace.transform, false);
            repPart.AddComponent<BoxCollider>().size = new Vector3(4f, 5f, 6f);
            var repExtra = new GameObject("ExtraChild");
            repExtra.transform.SetParent(replace.transform, false);

            var events = new List<ObjectChangeKind>();
            void OnChanges(ref ObjectChangeEventStream stream)
            {
                for (int i = 0; i < stream.length; i++) events.Add(stream.GetEventType(i));
            }
            var updated = new List<GameObject>();
            void OnUpdated(GameObject go) => updated.Add(go);

            ObjectChangeEvents.Publish();
            ObjectChangeEvents.changesPublished += OnChanges;
            PrefabUtility.prefabInstanceUpdated += OnUpdated;
            try
            {
                var saved = PrefabUtility.SaveAsPrefabAssetAndConnect(replace, AssetPath, InteractionMode.UserAction, out bool ok);
                ObjectChangeEvents.Publish();
                Assert.True(ok);
                Assert.Same(m_Asset, saved);
                Assert.True(PrefabUtility.IsOutermostPrefabInstanceRoot(replace));
                Assert.Same(outside.transform, replace.GetComponent<PrefabTestHolder>().link);
                Assert.True(m_Asset.GetComponent<PrefabTestHolder>().link == null);
                Assert.Equal(200, other.GetComponent<PrefabTestHolder>().count);
                Assert.Equal(new Vector3(9f, 9f, 9f), other.transform.Find("Part").GetComponent<BoxCollider>().size);
                Assert.NotNull(other.transform.Find("ExtraChild"));
                Assert.Contains(other, updated);
                Assert.Contains(replace, updated);
                Assert.Equal(new[] { ObjectChangeKind.ChangeGameObjectStructureHierarchy, ObjectChangeKind.UpdatePrefabInstances, ObjectChangeKind.CreateAssetObject }, events);

                // AutomatedAction control: emits UpdatePrefabInstances only.
                events.Clear();
                var ownInst = Instance();
                ownInst.GetComponent<PrefabTestHolder>().count = 250;
                PrefabUtility.RecordPrefabInstancePropertyModifications(ownInst.GetComponent<PrefabTestHolder>());
                PrefabUtility.SaveAsPrefabAssetAndConnect(ownInst, AssetPath, InteractionMode.AutomatedAction, out bool okAuto);
                ObjectChangeEvents.Publish();
                Assert.True(okAuto);
                Assert.Equal(250, m_Asset.GetComponent<PrefabTestHolder>().count);
                Assert.Equal(new[] { ObjectChangeKind.UpdatePrefabInstances }, events);
            }
            finally
            {
                ObjectChangeEvents.changesPublished -= OnChanges;
                PrefabUtility.prefabInstanceUpdated -= OnUpdated;
            }
        }

        /// <summary>Saving a base prefab while a dependent's LoadPrefabContents is open merges both
        /// field edits and newly added components into the open preview-scene contents, preserves
        /// overrides, and allows saving the contents cleanly afterwards (tests/projects/prefabstructuralsaves).</summary>
        [Fact]
        public void OpenLoadPrefabContentsReceivesAddedBaseComponentsAndSavesCleanly()
        {
            var (depFile, depRoot) = Dependent(NewDependentFile("OpenMergeDep"), m_File, m_Asset, null, 7400);
            Loaded(depFile);
            var contentsRoot = PrefabContents.Load(depFile, depFile.Path);
            try
            {
                contentsRoot.GetComponent<PrefabTestHolder>().label = "keptOverride";
                PrefabUtility.RecordPrefabInstancePropertyModifications(contentsRoot.GetComponent<PrefabTestHolder>());

                m_Asset.GetComponent<PrefabTestHolder>().count = 77;
                m_Asset.AddComponent<SphereCollider>().radius = 5f;
                var updated = new List<GameObject>();
                void OnUpdated(GameObject go) => updated.Add(go);
                PrefabUtility.prefabInstanceUpdated += OnUpdated;
                try
                {
                    Assert.NotNull(PrefabUtility.SavePrefabAsset(m_Asset));
                }
                finally
                {
                    PrefabUtility.prefabInstanceUpdated -= OnUpdated;
                }

                Assert.Contains(contentsRoot, updated);
                Assert.Equal(77, contentsRoot.GetComponent<PrefabTestHolder>().count);
                Assert.Equal("keptOverride", contentsRoot.GetComponent<PrefabTestHolder>().label);
                Assert.NotNull(contentsRoot.GetComponent<SphereCollider>());
                Assert.Equal(5f, contentsRoot.GetComponent<SphereCollider>().radius);
                Assert.True(PrefabAssets.CanReloadFromDisk(depFile, m_File, _ => new HashSet<string>()));
            }
            finally
            {
                PrefabContents.Unload(contentsRoot);
            }
        }

        /// <summary>Regression controls for overwriting prefabs across Regular/Variant transitions:
        /// no ghost PrefabInstance documents, no stale stripped docs cloned from a prior base,
        /// evicted old file IDs with surviving scene instances on Regular -> Variant, own-variant
        /// removed GameObjects, LoadPrefabContents cycle/post-connect saves, persistent child refusal,
        /// and unmeasured release isolation.</summary>
        [Fact]
        public void OverwriteTransitionsStrippedIdsFileIdSyncAndContentsSafetyControls()
        {
            // Helper to create a second standalone single-GO Regular prefab BaseB.
            LoadedFile MakeSinglePrefab(string name, int count, out GameObject root)
            {
                var guid = Guid.NewGuid().ToString("N");
                var f = new LoadedFile { Path = $"Assets/{name}.prefab", Guid = guid };
                using (ObjectRegistry.AsAssets())
                {
                    var go = new GameObject(name, bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                    var t = (Transform)ComponentFactory.Create(typeof(Transform), go, deserializing: true);
                    t.IsPersistentAsset = true;
                    go.m_Transform = t;
                    go.m_Components.Add(t);
                    var h = (PrefabTestHolder)ComponentFactory.Create(typeof(PrefabTestHolder), go, deserializing: true);
                    h.IsPersistentAsset = true;
                    h.count = count;
                    go.m_Components.Add(h);
                    f.Objects[500] = go;
                    f.Objects[501] = t;
                    f.Objects[502] = h;
                    f.MainObject = go;
                    f.Roots.Add(go);
                    m_Made.Add(go);
                    root = go;
                }
                AssetDatabaseRuntime.AddLoaded(f);
                m_Dependents.Add(f);
                Assert.True(PrefabAssets.Save(f));
                return f;
            }

            var baseAFile = MakeSinglePrefab("SingleBaseA", 10, out var baseA);
            var baseBFile = MakeSinglePrefab("SingleBaseB", 20, out var baseB);

            // 1. Variant -> Regular on a single-GO Variant (no unmatched children): 0 ghost PrefabInstances.
            var (varSingleFile, _) = Dependent(NewDependentFile("VarSingle"), baseAFile, baseA, null, 8100);
            Loaded(varSingleFile);
            var plainRep = new GameObject("PlainRep");
            m_Made.Add(plainRep);
            plainRep.AddComponent<PrefabTestHolder>().count = 99;
            PrefabUtility.SaveAsPrefabAsset(plainRep, varSingleFile.Path, out bool okPlainOverSingle);
            Assert.True(okPlainOverSingle);
            var plainDocs = UnityYamlText.Parse(TextOf(varSingleFile));
            Assert.DoesNotContain(plainDocs, d => d.ClassName == "PrefabInstance");
            Assert.DoesNotContain(plainDocs, d => d.Header.EndsWith(" stripped", StringComparison.Ordinal));

            // 2. VariantA (with stripped root doc from added SphereCollider) -> VariantB (with added BoxCollider):
            // 0 ghost BaseA PrefabInstances, and emitted stripped doc references ONLY BaseB.
            var (varStripFile, varStripRoot) = Dependent(NewDependentFile("VarStrip"), baseAFile, baseA, null, 8200);
            Loaded(varStripFile);
            varStripRoot.AddComponent<SphereCollider>().radius = 2f;
            Assert.True(PrefabAssets.Save(varStripFile));
            Assert.Contains(UnityYamlText.Parse(TextOf(varStripFile)), d => d.Header.EndsWith(" stripped", StringComparison.Ordinal));

            var instB = (GameObject)PrefabUtility.InstantiatePrefab(baseB);
            m_Made.Add(instB);
            instB.AddComponent<BoxCollider>().size = new Vector3(2f, 2f, 2f);
            PrefabUtility.SaveAsPrefabAsset(instB, varStripFile.Path, out bool okVarAToB);
            Assert.True(okVarAToB);
            var varBDocs = UnityYamlText.Parse(TextOf(varStripFile));
            var singlePi = Assert.Single(varBDocs, d => d.ClassName == "PrefabInstance");
            Assert.Contains(baseBFile.Guid, singlePi.Body.Get("m_SourcePrefab").Raw, StringComparison.OrdinalIgnoreCase);
            var strippedDocs = varBDocs.FindAll(d => d.Header.EndsWith(" stripped", StringComparison.Ordinal));
            Assert.NotEmpty(strippedDocs);
            foreach (var sd in strippedDocs)
            {
                Assert.Equal(singlePi.FileId, SceneFiles.ParseFileId(sd.Body.Get("m_PrefabInstance")));
                Assert.Contains(baseBFile.Guid, sd.Body.Get("m_CorrespondingSourceObject").Raw, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(baseAFile.Guid, sd.Body.Get("m_CorrespondingSourceObject").Raw, StringComparison.OrdinalIgnoreCase);
            }

            // 3. Regular -> Variant with pre-existing live scene instance: old fileID evicted, new fileID
            // reported by TryGetLocation, and pre-existing scene instance survives merge with remapped
            // Stored targets (Edited=true), RemovedGameObjectRefs, and ConflictDroppedSources.
            var regTargetFile = MakeSinglePrefab("RegTarget", 30, out var regTarget);
            Assert.True(AssetDatabaseRuntime.TryGetLocation(regTarget, out _, out long oldRegRootId));
            var regPeer = (GameObject)PrefabUtility.InstantiatePrefab(regTarget);
            m_Made.Add(regPeer);
            var regPeerData = PrefabLinks.Of(regPeer).Instance;
            regPeerData.Stored.Add((new ObjectRef(oldRegRootId, regTargetFile.Guid, 3), "m_Name", "PeerKeep", default));
            regPeerData.RemovedGameObjectRefs.Add(new ObjectRef(oldRegRootId, regTargetFile.Guid, 3));
            regPeerData.ConflictDroppedSources = new HashSet<(GameObject, long)> { (regPeer, oldRegRootId) };
            regPeerData.Edited = false;
            var instAForReg = (GameObject)PrefabUtility.InstantiatePrefab(baseA);
            m_Made.Add(instAForReg);
            instAForReg.GetComponent<PrefabTestHolder>().count = 44;
            PrefabUtility.RecordPrefabInstancePropertyModifications(instAForReg.GetComponent<PrefabTestHolder>());
            PrefabUtility.SaveAsPrefabAsset(instAForReg, regTargetFile.Path, out bool okRegToVar);
            Assert.True(okRegToVar);
            Assert.True(AssetDatabaseRuntime.TryGetLocation(regTarget, out _, out long newRegRootId));
            Assert.NotEqual(oldRegRootId, newRegRootId);
            Assert.Null(AssetDatabaseRuntime.Load(regTargetFile.Guid, oldRegRootId, typeof(GameObject)));
            Assert.False(regPeer.m_Destroyed);
            Assert.Equal(44, regPeer.GetComponent<PrefabTestHolder>().count);
            Assert.True(regPeerData.Edited);
            Assert.Contains(regPeerData.Stored, m => m.Target.FileId == newRegRootId && m.Path == "m_Name");
            Assert.Contains(regPeerData.RemovedGameObjectRefs, r => r.FileId == newRegRootId);
            Assert.Contains((regPeer, newRegRootId), regPeerData.ConflictDroppedSources);

            // 4. LoadPrefabContents cyclic nesting refusal, second save after SaveAsPrefabAssetAndConnect
            // without self-cycle, and persistent child asset refusal on existing prefab.
            Assert.Throws<NotSupportedException>(() => PrefabUtility.SaveAsPrefabAsset(m_AssetPart, AssetPath));
            var cRoot = PrefabContents.Load(m_File, AssetPath);
            try
            {
                var nestedSelf = Instance();
                nestedSelf.transform.SetParent(cRoot.transform, false);
                Assert.Equal("Cyclic nesting detected",
                    Assert.Throws<ArgumentException>(() => PrefabUtility.SaveAsPrefabAsset(cRoot, AssetPath)).Message);
                Object.DestroyImmediate(nestedSelf);

                cRoot.GetComponent<PrefabTestHolder>().count = 111;
                PrefabUtility.SaveAsPrefabAssetAndConnect(cRoot, AssetPath, InteractionMode.AutomatedAction, out bool okConn1);
                Assert.True(okConn1);
                cRoot.GetComponent<PrefabTestHolder>().count = 222;
                PrefabUtility.RecordPrefabInstancePropertyModifications(cRoot.GetComponent<PrefabTestHolder>());
                PrefabUtility.SaveAsPrefabAsset(cRoot, AssetPath, out bool okSave2);
                Assert.True(okSave2);
                Assert.Equal(222, m_Asset.GetComponent<PrefabTestHolder>().count);
                Assert.DoesNotContain(m_Guid, FileText(), StringComparison.OrdinalIgnoreCase);

                cRoot.GetComponent<PrefabTestHolder>().count = 333;
                PrefabUtility.RecordPrefabInstancePropertyModifications(cRoot.GetComponent<PrefabTestHolder>());
                PrefabUtility.SaveAsPrefabAssetAndConnect(cRoot, AssetPath, InteractionMode.AutomatedAction, out bool okConn2);
                Assert.True(okConn2);
                Assert.Equal(333, m_Asset.GetComponent<PrefabTestHolder>().count);
                Assert.DoesNotContain(m_Guid, FileText(), StringComparison.OrdinalIgnoreCase);

                // SaveAsPrefabAssetAndConnect of LoadPrefabContents to ANOTHER existing prefab, followed by
                // SaveAsPrefabAsset to that same other prefab, must not throw "Cyclic nesting detected".
                var otherForConnFile = MakeSinglePrefab("OtherForConn", 50, out var otherForConn);
                cRoot.GetComponent<PrefabTestHolder>().count = 444;
                PrefabUtility.SaveAsPrefabAssetAndConnect(cRoot, otherForConnFile.Path, InteractionMode.AutomatedAction, out bool okConnOther);
                Assert.True(okConnOther);
                cRoot.GetComponent<PrefabTestHolder>().count = 555;
                PrefabUtility.RecordPrefabInstancePropertyModifications(cRoot.GetComponent<PrefabTestHolder>());
                PrefabUtility.SaveAsPrefabAsset(cRoot, otherForConnFile.Path, out bool okSaveOther);
                Assert.True(okSaveOther);
                Assert.Equal(555, otherForConn.GetComponent<PrefabTestHolder>().count);
            }
            finally
            {
                PrefabContents.Unload(cRoot);
            }

            // 5. Saving an instance over its own Variant prefab after DestroyImmediate(Part) writes m_RemovedGameObjects.
            var (varOwnFile, varOwnAsset) = Dependent(NewDependentFile("VarOwnRem"), m_File, m_Asset, null, 8300);
            Loaded(varOwnFile);
            var varOwnInst = (GameObject)PrefabUtility.InstantiatePrefab(varOwnAsset);
            m_Made.Add(varOwnInst);
            Object.DestroyImmediate(varOwnInst.transform.Find("Part").gameObject);
            PrefabUtility.SaveAsPrefabAssetAndConnect(varOwnInst, varOwnFile.Path, InteractionMode.AutomatedAction, out bool okVarOwnRem);
            Assert.True(okVarOwnRem);
            var varOwnDocs = UnityYamlText.Parse(TextOf(varOwnFile));
            var varOwnPi = Assert.Single(varOwnDocs, d => d.ClassName == "PrefabInstance");
            var varOwnRemItem = Assert.Single(varOwnPi.Body.Get("m_Modification").Get("m_RemovedGameObjects").Items);
            Assert.Equal("{fileID: 200, guid: " + m_Guid + ", type: 3}", varOwnRemItem.Raw);

            // 6. Unmeasured release control: DestroyImmediate on instance child does not populate RemovedGameObjectRefs.
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                var unmInst = Instance();
                Object.DestroyImmediate(unmInst.transform.Find("Part").gameObject);
                Assert.Empty(PrefabLinks.Of(unmInst).Instance.RemovedGameObjectRefs);
            }
        }
    }
}
