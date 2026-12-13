using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Events;
using Xunit;
using Xunit.Abstractions;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    public class StartupAndInstantiatePerfTests
    {
        readonly ITestOutputHelper m_Output;

        public StartupAndInstantiatePerfTests(ITestOutputHelper output)
        {
            m_Output = output;
        }

        [Serializable]
        struct BlittableStats
        {
            public int Hp;
            public float Speed;
            public Vector3 Offset;
            public Color Tint;
        }

        [Serializable]
        struct MixedPayload
        {
            public int Id;
            public string Label;
            public Transform Target;
            [NonSerialized] public int RuntimeOnly;
        }

        [Serializable]
        struct CallbackStruct : ISerializationCallbackReceiver
        {
            public int Raw;
            [NonSerialized] public int BeforeCount;
            [NonSerialized] public int AfterCount;

            public void OnBeforeSerialize() => BeforeCount++;
            public void OnAfterDeserialize() => AfterCount++;
        }

        [Serializable]
        struct CtorDefaultStruct
        {
            public int Value;
            [NonSerialized] public int NonSerializedDefault;

            public CtorDefaultStruct()
            {
                Value = 0;
                NonSerializedDefault = 777;
            }
        }

        [Serializable]
        class NestedConfig
        {
            public string Key = "default";
            public float Weight = 1.5f;
            public Vector4 Bounds = new Vector4(1, 2, 3, 4);
            public Transform Anchor;
            [NonSerialized] public int RuntimeMarker = 314;
        }

        interface IPolyNode { }

        [Serializable]
        sealed class PolyBranch : IPolyNode
        {
            public int Value;
            public string Name;
            public Transform RefTransform;
            [SerializeReference] public IPolyNode Next;
        }

        sealed class BenchUiBehaviour : MonoBehaviour
        {
            public int Index;
            public float Alpha = 1f;
            public bool RaycastTarget = true;
            public string Text = "PoolItem";
            public Vector2 Size = new Vector2(120, 48);
            public Vector3 LocalOffset = new Vector3(1, 2, 3);
            public Quaternion Rotation = Quaternion.identity;
            public Color BaseColor = Color.white;
            public Color32 Tint32 = new Color32(255, 200, 128, 255);
            public Rect UvRect = new Rect(0, 0, 1, 1);
            public BlittableStats Stats;
            public MixedPayload Payload = new MixedPayload { RuntimeOnly = 555 };
            public CallbackStruct Callback;
            public NestedConfig Config = new NestedConfig();
            public UnityEvent OnClick = new UnityEvent();
            public Transform SelfTransform;
            public GameObject RootRef;
            public Material ExternalMaterial;
            public float[] Weights;
            public Vector3[] Offsets;
            public List<int> Tags;
            public List<string> Labels;
            public List<Transform> Children;
            public List<BlittableStats> StatHistory;
            public AnimationCurve Ease;
            public Gradient Palette;
            public RectOffset Padding;
            [SerializeReference] public IPolyNode RootNode;
            [SerializeReference] public IPolyNode SharedNode;

            [NonSerialized] public int AwakeCount;
            [NonSerialized] public int EnableCount;
            [NonSerialized] public int StartCount;

            void Awake() => AwakeCount++;
            void OnEnable() => EnableCount++;
            void Start() => StartCount++;
        }

        sealed class BenchItemBehaviour : MonoBehaviour
        {
            public int PoolSlot;
            public float Lifetime = 5f;
            public bool ActiveFlag = true;
            public string TagName = "Enemy";
            public Vector3 Velocity = new Vector3(0, 1, 0);
            public Color FlashColor = Color.red;
            public BenchUiBehaviour Controller;
            public Transform Pivot;
            public Mesh ExternalMesh;
            public int[] Indices;
            public List<MixedPayload> Payloads;
            public CtorDefaultStruct[] CtorStructs;

            [NonSerialized] public int AwakeCount;
            void Awake() => AwakeCount++;
        }

        static GameObject BuildRealisticPrefab(out Material sharedMat, out Mesh sharedMesh)
        {
            sharedMat = new Material(Shader.Find("Standard") ?? Shader.Create("Standard", 2000)) { name = "BenchSharedMat" };
            sharedMesh = new Mesh { name = "BenchSharedMesh" };
            var root = new GameObject("BenchPrefabRoot");
            root.AddComponent<RectTransform>();
            var rootUi = root.AddComponent<BenchUiBehaviour>();

            var children = new List<Transform>();
            for (int b = 0; b < 3; b++)
            {
                var branch = new GameObject($"Branch_{b}");
                branch.AddComponent<RectTransform>();
                branch.transform.SetParent(root.transform, false);
                var mf = branch.AddComponent<MeshFilter>();
                mf.sharedMesh = sharedMesh;
                var mr = branch.AddComponent<MeshRenderer>();
                mr.sharedMaterial = sharedMat;
                branch.AddComponent<CanvasRenderer>();
                branch.AddComponent<BoxCollider>();
                var item = branch.AddComponent<BenchItemBehaviour>();
                item.PoolSlot = b;
                item.Controller = rootUi;
                item.Pivot = branch.transform;
                item.ExternalMesh = sharedMesh;
                item.Indices = new int[] { 0, 1, 2, 3, 4, 5, 6, 7 };
                item.Payloads = new List<MixedPayload>
                {
                    new MixedPayload { Id = b * 10 + 1, Label = "P1", Target = root.transform, RuntimeOnly = 99 },
                    new MixedPayload { Id = b * 10 + 2, Label = "P2", Target = branch.transform, RuntimeOnly = 77 },
                };
                item.CtorStructs = new[] { new CtorDefaultStruct { Value = b + 1, NonSerializedDefault = 123 } };
                children.Add(branch.transform);

                for (int c = 0; c < 4; c++)
                {
                    var leaf = new GameObject($"Leaf_{b}_{c}");
                    leaf.AddComponent<RectTransform>();
                    leaf.transform.SetParent(branch.transform, false);
                    leaf.AddComponent<CanvasRenderer>();
                    var leafUi = leaf.AddComponent<BenchUiBehaviour>();
                    leafUi.Index = b * 4 + c;
                    leafUi.SelfTransform = leaf.transform;
                    leafUi.RootRef = root;
                    leafUi.ExternalMaterial = sharedMat;
                    leafUi.Stats = new BlittableStats { Hp = 100 + c, Speed = 3.5f, Offset = new Vector3(b, c, 0), Tint = Color.green };
                    leafUi.Payload = new MixedPayload { Id = c, Label = "Leaf", Target = branch.transform, RuntimeOnly = 42 };
                    leafUi.Callback = new CallbackStruct { Raw = b * 10 + c };
                    leafUi.Config = new NestedConfig { Key = $"k_{b}_{c}", Weight = 2f, Anchor = leaf.transform, RuntimeMarker = 999 };
                    leafUi.Weights = new float[16];
                    leafUi.Offsets = new Vector3[8];
                    leafUi.Tags = new List<int> { 1, 2, 3, 4, 5, 6, 7, 8 };
                    leafUi.Labels = new List<string> { "a", "b", "c", "d" };
                    leafUi.Children = new List<Transform> { branch.transform, leaf.transform };
                    leafUi.StatHistory = new List<BlittableStats>
                    {
                        new BlittableStats { Hp = 10, Speed = 1f, Offset = Vector3.one, Tint = Color.blue },
                        new BlittableStats { Hp = 20, Speed = 2f, Offset = Vector3.up, Tint = Color.cyan },
                    };
                    leafUi.Ease = AnimationCurve.Linear(0f, 0f, 1f, 1f);
                    leafUi.Palette = new Gradient();
                    leafUi.Padding = new RectOffset(4, 4, 2, 2);
                    var sharedNode = new PolyBranch { Value = 7, Name = "Shared", RefTransform = root.transform };
                    leafUi.RootNode = new PolyBranch { Value = 1, Name = "Root", RefTransform = branch.transform, Next = sharedNode };
                    leafUi.SharedNode = sharedNode;
                    children.Add(leaf.transform);
                }
            }

            rootUi.SelfTransform = root.transform;
            rootUi.RootRef = root;
            rootUi.ExternalMaterial = sharedMat;
            rootUi.Stats = new BlittableStats { Hp = 500, Speed = 10f, Offset = Vector3.forward, Tint = Color.yellow };
            rootUi.Payload = new MixedPayload { Id = 1, Label = "Root", Target = children[0], RuntimeOnly = 123 };
            rootUi.Callback = new CallbackStruct { Raw = 42 };
            rootUi.Config = new NestedConfig { Key = "root", Weight = 3f, Anchor = children[0], RuntimeMarker = 888 };
            rootUi.Weights = new float[32];
            rootUi.Offsets = new Vector3[16];
            rootUi.Tags = new List<int> { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160 };
            rootUi.Labels = new List<string> { "l0", "l1", "l2", "l3", "l4", "l5", "l6", "l7" };
            rootUi.Children = new List<Transform>(children.GetRange(0, 4));
            rootUi.StatHistory = new List<BlittableStats>(8);
            for (int i = 0; i < 8; i++)
                rootUi.StatHistory.Add(new BlittableStats { Hp = i, Speed = i * 0.5f, Offset = new Vector3(i, 0, 0), Tint = Color.white });
            rootUi.Ease = AnimationCurve.EaseInOut(0f, 0f, 1f, 1f);
            rootUi.Palette = new Gradient();
            rootUi.Padding = new RectOffset(8, 8, 8, 8);
            var rootShared = new PolyBranch { Value = 99, Name = "RootShared", RefTransform = children[0] };
            rootUi.RootNode = new PolyBranch { Value = 11, Name = "RootPoly", RefTransform = root.transform, Next = rootShared };
            rootUi.SharedNode = rootShared;
            return root;
        }

        [Fact]
        public void InstantiateCompiledCopierPreservesHierarchyRemappingStructsCallbacksAndLifecycle()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var prefab = BuildRealisticPrefab(out var sharedMat, out var sharedMesh);
            var poolParent = new GameObject("PoolParent");
            poolParent.AddComponent<RectTransform>();
            try
            {
                var origRootUi = prefab.GetComponent<BenchUiBehaviour>();
                origRootUi.Weights[0] = 3.25f;
                origRootUi.Offsets[0] = new Vector3(9, 8, 7);
                origRootUi.Text = null; // Null serialized string becomes "" on clone.

                var clone = Object.Instantiate(prefab, new Vector3(5, 6, 7), Quaternion.identity, poolParent.transform);
                try
                {
                    Assert.NotSame(prefab, clone);
                    Assert.Same(poolParent.transform, clone.transform.parent);
                    Assert.Equal("BenchPrefabRoot(Clone)", clone.name);
                    Assert.Equal(3, clone.transform.childCount);

                    var cloneRootUi = clone.GetComponent<BenchUiBehaviour>();
                    Assert.NotSame(origRootUi, cloneRootUi);
                    Assert.Equal("", cloneRootUi.Text);
                    Assert.Same(clone.transform, cloneRootUi.SelfTransform);
                    Assert.Same(clone, cloneRootUi.RootRef);
                    Assert.Same(sharedMat, cloneRootUi.ExternalMaterial);

                    // Blittable struct & collections copied deeply and independently.
                    Assert.Equal(500, cloneRootUi.Stats.Hp);
                    Assert.Equal(Vector3.forward, cloneRootUi.Stats.Offset);
                    Assert.NotSame(origRootUi.Weights, cloneRootUi.Weights);
                    Assert.Equal(3.25f, cloneRootUi.Weights[0]);
                    Assert.NotSame(origRootUi.Offsets, cloneRootUi.Offsets);
                    Assert.Equal(new Vector3(9, 8, 7), cloneRootUi.Offsets[0]);
                    Assert.NotSame(origRootUi.Tags, cloneRootUi.Tags);
                    Assert.Equal(origRootUi.Tags, cloneRootUi.Tags);
                    Assert.NotSame(origRootUi.Labels, cloneRootUi.Labels);
                    Assert.Equal(origRootUi.Labels, cloneRootUi.Labels);

                    // Internal hierarchy references in Lists and nested classes/structs remapped to clones.
                    var cloneBranch0 = clone.transform.GetChild(0);
                    Assert.Same(cloneBranch0, cloneRootUi.Children[0]);
                    Assert.Same(cloneBranch0, cloneRootUi.Payload.Target);
                    Assert.Same(cloneBranch0, cloneRootUi.Config.Anchor);

                    // Non-serialized field on struct keeps target constructor default (555), not source's (123).
                    Assert.Equal(1, cloneRootUi.Payload.Id);
                    Assert.Equal("Root", cloneRootUi.Payload.Label);
                    Assert.Equal(555, cloneRootUi.Payload.RuntimeOnly);
                    Assert.Equal(314, cloneRootUi.Config.RuntimeMarker);

                    // ISerializationCallbackReceiver on nested struct ran OnAfterDeserialize on clone.
                    Assert.Equal(42, cloneRootUi.Callback.Raw);
                    Assert.True(cloneRootUi.Callback.AfterCount >= 1);

                    // [SerializeReference] polymorphic DAG preserves shared reference identity & remaps refs.
                    var polyRoot = Assert.IsType<PolyBranch>(cloneRootUi.RootNode);
                    var polyShared = Assert.IsType<PolyBranch>(cloneRootUi.SharedNode);
                    Assert.NotSame(origRootUi.RootNode, polyRoot);
                    Assert.NotSame(origRootUi.SharedNode, polyShared);
                    Assert.Same(polyShared, polyRoot.Next);
                    Assert.Same(clone.transform, polyRoot.RefTransform);
                    Assert.Same(cloneBranch0, polyShared.RefTransform);

                    // Child component cross-references & struct list remapping + parameterless struct ctor.
                    var cloneItem0 = cloneBranch0.GetComponent<BenchItemBehaviour>();
                    Assert.Same(cloneRootUi, cloneItem0.Controller);
                    Assert.Same(cloneBranch0, cloneItem0.Pivot);
                    Assert.Same(sharedMesh, cloneItem0.ExternalMesh);
                    Assert.Equal(2, cloneItem0.Payloads.Count);
                    Assert.Same(clone.transform, cloneItem0.Payloads[0].Target);
                    Assert.Same(cloneBranch0, cloneItem0.Payloads[1].Target);
                    Assert.Equal(0, cloneItem0.Payloads[0].RuntimeOnly);
                    Assert.Single(cloneItem0.CtorStructs);
                    Assert.Equal(1, cloneItem0.CtorStructs[0].Value);
                    Assert.Equal(777, cloneItem0.CtorStructs[0].NonSerializedDefault);

                    // Built-in mutable serialized classes deep-copied.
                    Assert.NotSame(origRootUi.Ease, cloneRootUi.Ease);
                    Assert.NotSame(origRootUi.Palette, cloneRootUi.Palette);
                    Assert.NotSame(origRootUi.Padding, cloneRootUi.Padding);
                    Assert.Equal(8, cloneRootUi.Padding.left);
                    Assert.NotSame(origRootUi.OnClick, cloneRootUi.OnClick);

                    // Awake & OnEnable ran once, and Start runs once via Lifecycle.RunPendingStarts().
                    Assert.Equal(1, cloneRootUi.AwakeCount);
                    Assert.Equal(1, cloneRootUi.EnableCount);
                    Assert.Equal(0, cloneRootUi.StartCount);
                    Lifecycle.RunPendingStarts();
                    Assert.Equal(1, cloneRootUi.StartCount);
                    Lifecycle.RunPendingStarts();
                    Assert.Equal(1, cloneRootUi.StartCount);
                }
                finally
                {
                    Object.DestroyImmediate(clone);
                }
            }
            finally
            {
                Object.DestroyImmediate(poolParent);
                Object.DestroyImmediate(prefab);
                Object.DestroyImmediate(sharedMat);
                Object.DestroyImmediate(sharedMesh);
            }
        }

        [Fact]
        public void CompiledInstantiateAndCopyPlansDoNotPinCollectibleAssemblyLoadContext()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var weakAlc = RunCollectibleInstantiateAndUnload(clearCachesExplicitly: false);
            for (int i = 0; i < 12 && weakAlc.IsAlive; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            Assert.False(weakAlc.IsAlive, "Collectible AssemblyLoadContext must unload without strong static Type roots");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference RunCollectibleInstantiateAndUnload(bool clearCachesExplicitly)
        {
            const string source = @"
using System;
using System.Collections.Generic;
using UnityEngine;

namespace CollectibleProbe
{
    [Serializable]
    public struct PlainData { public int A; public Vector3 B; }

    [Serializable]
    public struct MixedData
    {
        public string Name;
        public Transform Ref;
        [NonSerialized] public int Ephemeral;
    }

    [Serializable]
    public class NestedData { public string Key = ""ok""; public Transform Anchor; }

    [Serializable]
    public class PolyLeaf { public int Code; public Transform Target; }

    public class ProbeBehaviour : MonoBehaviour
    {
        public int Count;
        public string Title;
        public Transform Self;
        public PlainData Plain;
        public MixedData Mixed = new MixedData { Ephemeral = 99 };
        public NestedData Nested = new NestedData();
        public PlainData[] PlainArray;
        public MixedData[] MixedArray;
        public List<PlainData> PlainList;
        public List<MixedData> MixedList;
        public List<NestedData> NestedList;
        public List<Transform> RefList;
        [SerializeReference] public object Poly;
    }
}";
            var tree = CSharpSyntaxTree.ParseText(source);
            var refs = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(List<>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(GameObject).Assembly.Location),
            };
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            var sysRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
            if (File.Exists(sysRuntime)) refs.Add(MetadataReference.CreateFromFile(sysRuntime));

            var compilation = CSharpCompilation.Create(
                "CollectibleInstantiateProbe_" + Guid.NewGuid().ToString("N"),
                new[] { tree },
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            using var pe = new MemoryStream();
            var emit = compilation.Emit(pe);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            pe.Position = 0;

            var alc = new AssemblyLoadContext("O082CollectibleAlc", isCollectible: true);
            var weakAlc = new WeakReference(alc);
            try
            {
                var asm = alc.LoadFromStream(pe);
                var behType = asm.GetType("CollectibleProbe.ProbeBehaviour", throwOnError: true);
                var plainType = asm.GetType("CollectibleProbe.PlainData", throwOnError: true);
                var mixedType = asm.GetType("CollectibleProbe.MixedData", throwOnError: true);
                var nestedType = asm.GetType("CollectibleProbe.NestedData", throwOnError: true);
                var polyType = asm.GetType("CollectibleProbe.PolyLeaf", throwOnError: true);

                var go = new GameObject("CollectiblePrefab");
                var comp = go.AddComponent(behType);
                behType.GetField("Count").SetValue(comp, 42);
                behType.GetField("Title").SetValue(comp, "hello");
                behType.GetField("Self").SetValue(comp, go.transform);

                var plainArr = Array.CreateInstance(plainType, 2);
                behType.GetField("PlainArray").SetValue(comp, plainArr);

                var mixedArr = Array.CreateInstance(mixedType, 1);
                var mixedVal = Activator.CreateInstance(mixedType);
                mixedType.GetField("Name").SetValue(mixedVal, "m1");
                mixedType.GetField("Ref").SetValue(mixedVal, go.transform);
                mixedArr.SetValue(mixedVal, 0);
                behType.GetField("MixedArray").SetValue(comp, mixedArr);

                var mixedListType = typeof(List<>).MakeGenericType(mixedType);
                var mixedList = (System.Collections.IList)Activator.CreateInstance(mixedListType);
                mixedList.Add(mixedVal);
                behType.GetField("MixedList").SetValue(comp, mixedList);

                var plainListType = typeof(List<>).MakeGenericType(plainType);
                var plainList = (System.Collections.IList)Activator.CreateInstance(plainListType);
                plainList.Add(Activator.CreateInstance(plainType));
                behType.GetField("PlainList").SetValue(comp, plainList);

                var nestedListType = typeof(List<>).MakeGenericType(nestedType);
                var nestedList = (System.Collections.IList)Activator.CreateInstance(nestedListType);
                var nestedInst = Activator.CreateInstance(nestedType);
                nestedType.GetField("Anchor").SetValue(nestedInst, go.transform);
                nestedList.Add(nestedInst);
                behType.GetField("NestedList").SetValue(comp, nestedList);

                behType.GetField("RefList").SetValue(comp, new List<Transform> { go.transform });

                var polyInst = Activator.CreateInstance(polyType);
                polyType.GetField("Code").SetValue(polyInst, 7);
                polyType.GetField("Target").SetValue(polyInst, go.transform);
                behType.GetField("Poly").SetValue(comp, polyInst);

                // Instantiate twice to exercise both compile and cached fast-path.
                var clone1 = Object.Instantiate(go);
                var clone2 = Object.Instantiate(go);
                var cloneComp = clone1.GetComponent(behType);
                Assert.Equal(42, behType.GetField("Count").GetValue(cloneComp));
                Assert.Same(clone1.transform, behType.GetField("Self").GetValue(cloneComp));

                Object.DestroyImmediate(clone1);
                Object.DestroyImmediate(clone2);
                Object.DestroyImmediate(go);
            }
            finally
            {
                // Clear pre-existing non-CWT caches (`SerializationRules.s_Members` and `ScriptMessages`),
                // deliberately leaving `ObjectConstruction.s_Plans`, `SerializationRules.s_Factories`,
                // `SerializedCopier.s_Plans`, `s_StructArrayCopiers`, and `s_StructListCopiers` untouched
                // when `clearCachesExplicitly == false` so the test proves CWT ephemeron collectibility.
                Lifecycle.RemoveDomainBehaviours(alc);
                ScriptMessages.ClearCache();
                if (clearCachesExplicitly)
                {
                    SerializationRules.ClearCache();
                }
                else
                {
                    var membersField = typeof(SerializationRules).GetField("s_Members", BindingFlags.Static | BindingFlags.NonPublic);
                    ((System.Collections.IDictionary)membersField.GetValue(null)).Clear();
                }
                alc.Unload();
            }
            return weakAlc;
        }

        [Serializable]
        class BaseListElement
        {
            public string SerializedPayload = "";
        }

        [Serializable]
        sealed class DerivedCallbackListElement : BaseListElement, ISerializationCallbackReceiver
        {
            [NonSerialized] public string LiveValue = "";
            public void OnBeforeSerialize() => SerializedPayload = LiveValue;
            public void OnAfterDeserialize() { }
        }

        sealed class DerivedElementHolder : MonoBehaviour
        {
            public BaseListElement[] ArrayItems;
            public List<BaseListElement> ListItems;
        }

        [Fact]
        public void CompositeClassCollectionsInvokeDerivedOnBeforeSerialize()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var go = new GameObject("DerivedHolder");
            var holder = go.AddComponent<DerivedElementHolder>();
            holder.ArrayItems = new BaseListElement[] { new DerivedCallbackListElement { LiveValue = "from-array" } };
            holder.ListItems = new List<BaseListElement> { new DerivedCallbackListElement { LiveValue = "from-list" } };
            var clone = Object.Instantiate(go);
            try
            {
                var clonedHolder = clone.GetComponent<DerivedElementHolder>();
                Assert.Single(clonedHolder.ArrayItems);
                Assert.Equal("from-array", clonedHolder.ArrayItems[0].SerializedPayload);
                Assert.Single(clonedHolder.ListItems);
                Assert.Equal("from-list", clonedHolder.ListItems[0].SerializedPayload);
            }
            finally
            {
                Object.DestroyImmediate(clone);
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void NativeGlyphSourceCachesByKeyDistinctFaceIndexAndInvalidatesOnFileChange()
        {
            var prevCall = NativeGlyphSource.s_CallForTests;
            var tmpDir = Path.Combine(Path.GetTempPath(), "unbound-font-cache-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                NativeGlyphSource.ClearCache();
                var fontPath = Path.Combine(tmpDir, "sample.ttf");
                var metaPath = fontPath + ".meta";
                File.WriteAllBytes(fontPath, new byte[] { 1, 2, 3, 4 });
                File.WriteAllText(metaPath, "fileFormatVersion: 2\n");
                var escapedPath = System.Text.Json.JsonEncodedText.Encode(fontPath).ToString();

                int calls = 0;
                ulong nextHandle = 100;
                bool failNext = false;
                NativeGlyphSource.s_CallForTests = req =>
                {
                    calls++;
                    if (failNext) return "";
                    ulong h = ++nextHandle;
                    return $"{{\"handle\":{h},\"unitsPerEm\":1000,\"ascender\":800,\"descender\":-200,\"lineGap\":0,\"yMax\":900,\"yMin\":-200,\"family\":\"TestFont\",\"style\":\"Regular\",\"path\":\"{escapedPath}\",\"found\":true,\"settings\":{{\"fontSize\":16,\"textureCase\":-2,\"characterSpacing\":0,\"characterPadding\":1,\"fontNames\":[\"OriginalName\"],\"fallbackFonts\":[\"fb1\"],\"renderingMode\":0,\"ascentCalculationMode\":1,\"shouldRoundAdvanceValue\":true}}}}";
                };

                // Repeated opens of same (file, faceIndex=0) hit managed cache -> 1 FFI call.
                var f0a = NativeGlyphSource.OpenFile(fontPath, faceIndex: 0, quiet: true);
                var f0b = NativeGlyphSource.OpenFile(fontPath, faceIndex: 0, quiet: true);
                Assert.NotNull(f0a);
                Assert.NotNull(f0b);
                Assert.Equal(f0a.Handle, f0b.Handle);
                Assert.Equal(1, calls);

                // Distinct faceIndex must miss cache and issue a new FFI call.
                var f1 = NativeGlyphSource.OpenFile(fontPath, faceIndex: 1, quiet: true);
                Assert.NotNull(f1);
                Assert.NotEqual(f0a.Handle, f1.Handle);
                Assert.Equal(2, calls);

                // Modifying the file on disk (changing length) invalidates the cache cleanly.
                File.WriteAllBytes(fontPath, new byte[] { 1, 2, 3, 4, 5, 6 });
                var f0Edited = NativeGlyphSource.OpenFile(fontPath, faceIndex: 0, quiet: true);
                Assert.NotNull(f0Edited);
                Assert.NotEqual(f0a.Handle, f0Edited.Handle);
                Assert.Equal(3, calls);

                // OpenBuiltin caches metadata without leaking mutable HasGlyphData across instances.
                var b1 = NativeGlyphSource.OpenBuiltin("LegacyRuntime");
                b1.HasGlyphData = false;
                var b2 = NativeGlyphSource.OpenBuiltin("LegacyRuntime");
                Assert.Equal(b1.Handle, b2.Handle);
                Assert.True(b2.HasGlyphData);
                Assert.Equal(4, calls);

                // OpenGuid caches with file + .meta stamps, clones Settings arrays, invalidates on .meta edit,
                // bypasses on ReloadImported, and evicts on failed reload.
                var g1 = NativeGlyphSource.OpenGuid("abcdef0123456789abcdef0123456789");
                g1.Settings.FontNames[0] = "Mutated";
                var g2 = NativeGlyphSource.OpenGuid("abcdef0123456789abcdef0123456789");
                Assert.Equal(g1.Handle, g2.Handle);
                Assert.Equal("OriginalName", g2.Settings.FontNames[0]);
                Assert.Equal(5, calls);

                // Editing .meta invalidates s_GuidCache cleanly.
                File.WriteAllText(metaPath, "fileFormatVersion: 2\n# updated meta\n");
                var gMetaEdited = NativeGlyphSource.OpenGuid("abcdef0123456789abcdef0123456789");
                Assert.NotEqual(g1.Handle, gMetaEdited.Handle);
                Assert.Equal(6, calls);

                // Explicit bypassCache (ReloadImported) reloads.
                var gReload = NativeGlyphSource.OpenGuid("abcdef0123456789abcdef0123456789", bypassCache: true);
                Assert.NotEqual(gMetaEdited.Handle, gReload.Handle);
                Assert.Equal(7, calls);

                // Failed reload evicts stale cache entry so next open calls native again.
                failNext = true;
                Assert.Null(NativeGlyphSource.OpenGuid("abcdef0123456789abcdef0123456789", quiet: true, bypassCache: true));
                Assert.Equal(8, calls);
                failNext = false;
                var gRecovered = NativeGlyphSource.OpenGuid("abcdef0123456789abcdef0123456789");
                Assert.NotNull(gRecovered);
                Assert.NotEqual(gReload.Handle, gRecovered.Handle);
                Assert.Equal(9, calls);

                // OpenNames and OpenEditorResource deduplicate repeat calls.
                var n1 = NativeGlyphSource.OpenNames(new[] { "Arial" });
                var n2 = NativeGlyphSource.OpenNames(new[] { "Arial" });
                Assert.Equal(n1.Handle, n2.Handle);
                Assert.Equal(10, calls);
                var e1 = NativeGlyphSource.OpenEditorResource(42);
                var e2 = NativeGlyphSource.OpenEditorResource(42);
                Assert.Equal(e1.Handle, e2.Handle);
                Assert.Equal(11, calls);
            }
            finally
            {
                NativeGlyphSource.s_CallForTests = prevCall;
                NativeGlyphSource.ClearCache();
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            }
        }

        [Fact]
        [Trait("Category", "O082Bench")]
        public void BenchInstantiateAndShaderDeclParse()
        {
            if (Environment.GetEnvironmentVariable("UNBOUND_O082_BENCH") != "1")
                return;

            using var release = TestRelease.Pin(TestRelease.Measured);
            var prefab = BuildRealisticPrefab(out var sharedMat, out var sharedMesh);
            var poolParent = new GameObject("PoolContainer");
            poolParent.AddComponent<RectTransform>();

            try
            {
                for (int i = 0; i < 10; i++)
                {
                    var w = Object.Instantiate(prefab, poolParent.transform);
                    Object.DestroyImmediate(w);
                }

                const int count = 200;
                var clones = new GameObject[count];

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                long allocBeforeParented = GC.GetAllocatedBytesForCurrentThread();
                var swParented = Stopwatch.StartNew();
                for (int i = 0; i < count; i++)
                    clones[i] = Object.Instantiate(prefab, Vector3.zero, Quaternion.identity, poolParent.transform);
                swParented.Stop();
                long allocParented = GC.GetAllocatedBytesForCurrentThread() - allocBeforeParented;
                for (int i = 0; i < count; i++) Object.DestroyImmediate(clones[i]);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                long allocBeforeRoot = GC.GetAllocatedBytesForCurrentThread();
                var swRoot = Stopwatch.StartNew();
                for (int i = 0; i < count; i++)
                    clones[i] = Object.Instantiate(prefab);
                swRoot.Stop();
                long allocRoot = GC.GetAllocatedBytesForCurrentThread() - allocBeforeRoot;
                for (int i = 0; i < count; i++) Object.DestroyImmediate(clones[i]);

                var sb = new StringBuilder();
                for (int i = 0; i < 200; i++)
                    sb.Append("float fn_").Append(i).Append("(float4 v) { return dot(v, float4(1,2,3,4)); }\\n");
                string passSrc = sb.ToString();
                string sampleJson =
                    $"{{\"found\":true,\"builtin\":false,\"supported\":true,\"serialized_subshader_count\":1,\"serialized_subshaders_known\":true,\"serialized_subshaders\":null,\"subshaders_known\":true,\"keywords_known\":true,\"transient\":false,\"reason\":\"\",\"subshaders\":[{{\"tags\":[[\"RenderType\",\"Opaque\"],[\"Queue\",\"Geometry\"]],\"lod\":200,\"runs\":true,\"passes\":[{{\"name\":\"FORWARD\",\"tags\":[[\"LightMode\",\"ForwardBase\"]],\"keyword_sets\":[[\"_\",\"INSTANCING_ON\"],[\"_\",\"KEY_A\",\"KEY_B\"]],\"keyword_sets_reason\":\"\",\"keyword_sets_transient\":false,\"procedural_instancing\":false,\"instancing\":true,\"is_grab_pass\":false,\"source_code\":\"{passSrc}\",\"stages\":3,\"stage_keywords\":[[\"INSTANCING_ON\",3],[\"KEY_A\",2]]}},{{\"name\":\"SHADOWCASTER\",\"tags\":[[\"LightMode\",\"ShadowCaster\"]],\"keyword_sets\":[[\"_\",\"SHADOWS_DEPTH\"]],\"keyword_sets_reason\":\"\",\"keyword_sets_transient\":false,\"procedural_instancing\":false,\"instancing\":true,\"is_grab_pass\":false,\"source_code\":\"{passSrc}\",\"stages\":3,\"stage_keywords\":[[\"SHADOWS_DEPTH\",1]]}}]}}],\"keywords\":[{{\"name\":\"INSTANCING_ON\",\"local\":false,\"dynamic\":false}},{{\"name\":\"KEY_A\",\"local\":true,\"dynamic\":false}},{{\"name\":\"KEY_B\",\"local\":true,\"dynamic\":false}}]}}";

                var prevCall = ShaderDeclarations.s_CallForTests;
                try
                {
                    ShaderDeclarations.s_CallForTests = (_, _) => sampleJson;
                    ShaderDeclarations.ResetForTests();
                    _ = ShaderDeclarations.Of(Shader.Create("WarmupShader", 2000));
                    ShaderDeclarations.ResetForTests();

                    var shaders = new Shader[50];
                    for (int i = 0; i < shaders.Length; i++)
                        shaders[i] = Shader.Create($"Bench/ParseShader{i}", 2000);

                    long allocBeforeParse = GC.GetAllocatedBytesForCurrentThread();
                    var swParse = Stopwatch.StartNew();
                    for (int i = 0; i < shaders.Length; i++)
                        _ = ShaderDeclarations.Of(shaders[i]);
                    swParse.Stop();
                    long allocParse = GC.GetAllocatedBytesForCurrentThread() - allocBeforeParse;

                    m_Output.WriteLine(
                        $"BENCH C# Instantiate parented ({count}x): {swParented.Elapsed.TotalMilliseconds:F2} ms ({swParented.Elapsed.TotalMilliseconds / count:F3} ms/op, {allocParented / count / 1024.0:F1} KB/op)");
                    m_Output.WriteLine(
                        $"BENCH C# Instantiate rootless ({count}x): {swRoot.Elapsed.TotalMilliseconds:F2} ms ({swRoot.Elapsed.TotalMilliseconds / count:F3} ms/op, {allocRoot / count / 1024.0:F1} KB/op)");
                    m_Output.WriteLine(
                        $"BENCH C# ShaderDeclarations.Of cold parse (50x): {swParse.Elapsed.TotalMilliseconds:F2} ms ({swParse.Elapsed.TotalMilliseconds / 50.0:F3} ms/op, {allocParse / 50.0 / 1024.0:F1} KB/op)");
                }
                finally
                {
                    ShaderDeclarations.s_CallForTests = prevCall;
                    ShaderDeclarations.ResetForTests();
                }
            }
            finally
            {
                Object.DestroyImmediate(poolParent);
                Object.DestroyImmediate(prefab);
                Object.DestroyImmediate(sharedMat);
                Object.DestroyImmediate(sharedMesh);
            }
        }
    }
}
