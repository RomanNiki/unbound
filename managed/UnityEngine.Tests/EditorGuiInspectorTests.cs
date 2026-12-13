#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unbound.Editor;
using Unbound.Host;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine.Serialization;
using Xunit;

namespace UnityEngine.Tests
{
    [Flags]
    public enum E011TestAbilityFlags
    {
        None = 0,
        Jump = 1 << 0,
        Dash = 1 << 1,
        Glide = 1 << 2,
        Climb = 1 << 3,
    }

    [Flags]
    public enum E011OutOfOrderFlags
    {
        Gamma = 1 << 2,
        None = 0,
        Alpha = 1 << 0,
        Beta = 1 << 1,
        Everything = -1,
    }

    [Flags]
    public enum E011UlongFlags : ulong
    {
        None = 0UL,
        Low = 1UL << 0,
        HighBit = 1UL << 63,
    }

    [ExecuteAlways]
    public class E011ExecuteAlwaysResetBehaviour : MonoBehaviour
    {
        public static int AwakeCalls;
        public static int OnEnableCalls;
        public float power = 10f;

        void Awake() => AwakeCalls++;
        void OnEnable() => OnEnableCalls++;
    }

    public class E011EnumAlignmentBehaviour : MonoBehaviour
    {
        public E011OutOfOrderFlags outOfOrderFlags = E011OutOfOrderFlags.Alpha | E011OutOfOrderFlags.Gamma;
        public E011UlongFlags ulongFlags = E011UlongFlags.HighBit;
    }

    [Serializable]
    public abstract class E011AbilityPayload { }

    [Serializable]
    public class E011FireballPayload : E011AbilityPayload
    {
        public float radius = 2.5f;
    }

    [AddComponentMenu("Gameplay/E011 Test Hero", 10)]
    public class E011InspectorTestBehaviour : MonoBehaviour
    {
        [Header("Combat")]
        [Space(14f)]
        [Tooltip("Current hit points")]
        [Range(0f, 100f)]
        [FormerlySerializedAs("oldHp")]
        [InspectorName("Display HP")]
        public float health = 50f;

        [Min(1f)]
        public float armor = 5f;

        [TextArea(2, 6)]
        public string bio = "Hero";

        [ColorUsage(false, true)]
        public Color glowColor = new Color(2f, 1f, 0.5f, 1f);

        public E011TestAbilityFlags abilities = E011TestAbilityFlags.Jump | E011TestAbilityFlags.Glide;

        [HideInInspector]
        public int secretSeed = 42;

        [SerializeReference]
        public E011AbilityPayload payload = new E011FireballPayload();

        public Object linkedTarget;

        public int resetCallCount;

        void Reset()
        {
            health = 88f;
            resetCallCount++;
        }
    }

    [AddComponentMenu("")]
    public class E011HiddenMenuBehaviour : MonoBehaviour { }

    [Collection("Frames")]
    public class EditorGuiInspectorTests : IDisposable
    {
        const uint MagicPropsV2 = 0x32504255; // "UBP2"
        const uint MagicOpReq = 0x31514255;   // "UBQ1"
        const uint MagicOpResp = 0x31524255;  // "UBR1"

        const int OpGameObjectModify = 53;
        const int OpTransformSet = 54;
        const int OpComponentReset = 61;
        const int OpComponentPasteAsNew = 62;
        const int OpComponentCatalogGet = 63;
        const int OpMultiPropertySet = 64;
        const int OpObjectIconSet = 65;
        const int OpFindReferencesInScene = 66;
        const int OpColliderEditSet = 67;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly bool m_PrevPlaying = EditorSession.IsPlaying;
        readonly SceneData m_PrevActive = SceneRegistry.Active;
        readonly SceneData m_Scene;
        readonly List<GameObject> m_Objects = new();

        public EditorGuiInspectorTests()
        {
            EditorSession.IsPlaying = false;
            Undo.ClearAll();
            m_Scene = SceneRegistry.Create("E011InspectorTestScene", "", 0);
            m_Scene.IsLoaded = true;
            SceneRegistry.Loaded.Add(m_Scene);
            SceneRegistry.Active = m_Scene;
        }

        public void Dispose()
        {
            EditModeView.EditingCollider = null;
            Selection.objects = Array.Empty<Object>();
            for (int i = m_Objects.Count - 1; i >= 0; i--)
            {
                if (m_Objects[i] != null && !m_Objects[i].m_Destroyed)
                    Object.DestroyImmediate(m_Objects[i]);
            }
            SceneRegistry.Loaded.Remove(m_Scene);
            SceneRegistry.Active = m_PrevActive;
            EditorSession.IsPlaying = m_PrevPlaying;
            Undo.ClearAll();
            m_Release.Dispose();
        }

        GameObject MakeGo(string name)
        {
            var go = new GameObject(name);
            if (go.m_Scene != m_Scene.Handle)
                SceneRegistry.MoveToScene(go, m_Scene);
            m_Objects.Add(go);
            return go;
        }

        static string GoHandle(GameObject go) => $"go:{EditorSession.SessionGeneration}:{go.GetInstanceID()}";
        static string CompHandle(Component c) => $"comp:{EditorSession.SessionGeneration}:{c.GetInstanceID()}";

        static void WriteUtf8(BinaryWriter w, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            w.Write((uint)bytes.Length);
            w.Write(bytes);
        }

        static string ReadUtf8(BinaryReader r)
        {
            int len = (int)r.ReadUInt32();
            return len <= 0 ? "" : Encoding.UTF8.GetString(r.ReadBytes(len));
        }

        static void WriteStrList(BinaryWriter w, params string[] items)
        {
            w.Write((uint)items.Length);
            foreach (var s in items) WriteUtf8(w, s);
        }

        static void SkipBinVal(BinaryReader r)
        {
            byte tag = r.ReadByte();
            switch (tag)
            {
                case 0: break;
                case 1: r.ReadByte(); break;
                case 2: r.ReadInt64(); break;
                case 3: r.ReadDouble(); break;
                case 4: ReadUtf8(r); break;
                case 5:
                    uint n = r.ReadUInt32();
                    for (uint i = 0; i < n; i++) SkipBinVal(r);
                    break;
                case 6:
                    uint k = r.ReadUInt32();
                    for (uint i = 0; i < k; i++) { ReadUtf8(r); SkipBinVal(r); }
                    break;
                default:
                    throw new InvalidOperationException($"Unknown tag {tag}");
            }
        }

        static object? ReadBinValObj(BinaryReader r)
        {
            byte tag = r.ReadByte();
            switch (tag)
            {
                case 0: return null;
                case 1: return r.ReadByte() != 0;
                case 2: return r.ReadInt64();
                case 3: return r.ReadDouble();
                case 4: return ReadUtf8(r);
                case 5:
                {
                    int n = (int)r.ReadUInt32();
                    var list = new List<object?>(n);
                    for (int i = 0; i < n; i++) list.Add(ReadBinValObj(r));
                    return list;
                }
                case 6:
                {
                    int k = (int)r.ReadUInt32();
                    var dict = new Dictionary<string, object?>(k);
                    for (int i = 0; i < k; i++) dict[ReadUtf8(r)] = ReadBinValObj(r);
                    return dict;
                }
                default:
                    throw new InvalidOperationException($"Unknown tag {tag}");
            }
        }

        static (bool Ok, object? Val, string Err) DecodeOpResp(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicOpResp, r.ReadUInt32());
            byte status = r.ReadByte();
            if (status == 0)
            {
                bool hasVal = r.ReadByte() != 0;
                return (true, hasVal ? ReadBinValObj(r) : null, "");
            }
            string code = ReadUtf8(r);
            string msg = ReadUtf8(r);
            return (false, null, $"{code}: {msg}");
        }

        sealed class DecodedProp
        {
            public string Path = "";
            public string Name = "";
            public string PropType = "";
            public byte PropFlags;
            public ushort AttrMask;
            public List<string> Headers = new();
            public float? Space;
            public string? Tooltip;
            public (float Min, float Max)? Range;
            public float? MinVal;
            public (int Min, int Max)? TextArea;
            public (bool ShowAlpha, bool Hdr)? ColorUsage;
            public string? FormerlySerializedAs;
            public string? ManagedRefBase;
            public string? ManagedRefCur;
            public string? InspectorName;
            public object? Value;
        }

        static (uint TargetCount, int PrimaryId, bool IsDebug, Dictionary<string, DecodedProp> Props) DecodeUbp2(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicPropsV2, r.ReadUInt32());
            uint targetCount = r.ReadUInt32();
            int primaryId = r.ReadInt32();
            _ = r.ReadInt64(); // primaryLocalFileId
            bool isDebug = (r.ReadByte() & 1) != 0;
            uint count = r.ReadUInt32();
            var map = new Dictionary<string, DecodedProp>();
            for (uint i = 0; i < count; i++)
            {
                var p = new DecodedProp
                {
                    Path = ReadUtf8(r),
                    Name = ReadUtf8(r),
                    PropType = ReadUtf8(r),
                };
                _ = ReadUtf8(r); // typeName
                p.PropFlags = r.ReadByte();
                p.AttrMask = r.ReadUInt16();
                if ((p.AttrMask & (1 << 0)) != 0)
                {
                    ushort hc = r.ReadUInt16();
                    for (int h = 0; h < hc; h++) p.Headers.Add(ReadUtf8(r));
                }
                if ((p.AttrMask & (1 << 1)) != 0) p.Space = r.ReadSingle();
                if ((p.AttrMask & (1 << 2)) != 0) p.Tooltip = ReadUtf8(r);
                if ((p.AttrMask & (1 << 3)) != 0) p.Range = (r.ReadSingle(), r.ReadSingle());
                if ((p.AttrMask & (1 << 4)) != 0) p.MinVal = r.ReadSingle();
                if ((p.AttrMask & (1 << 5)) != 0) p.TextArea = (r.ReadInt32(), r.ReadInt32());
                if ((p.AttrMask & (1 << 6)) != 0)
                {
                    byte cu = r.ReadByte();
                    p.ColorUsage = ((cu & 1) != 0, (cu & 2) != 0);
                }
                if ((p.AttrMask & (1 << 7)) != 0) p.FormerlySerializedAs = ReadUtf8(r);
                if ((p.AttrMask & (1 << 8)) != 0)
                {
                    p.ManagedRefBase = ReadUtf8(r);
                    p.ManagedRefCur = ReadUtf8(r);
                }
                if ((p.AttrMask & (1 << 9)) != 0) p.InspectorName = ReadUtf8(r);
                p.Value = ReadBinValObj(r);
                map[p.Path] = p;
            }
            return (targetCount, primaryId, isDebug, map);
        }

        [Fact]
        public void Ubp2_EmitsAllInspectorAttributesAndDebugModeHiddenFields()
        {
            var go = MakeGo("Hero");
            var comp = go.AddComponent<E011InspectorTestBehaviour>();

            // Normal mode: rich attribute metadata present, [HideInInspector] hidden.
            var normal = DecodeUbp2(EditorGuiNativeBridge.ReadComponentPropertiesBytesForTests(new[] { comp.GetInstanceID() }, debugMode: false));
            Assert.Equal(1u, normal.TargetCount);
            Assert.Equal(comp.GetInstanceID(), normal.PrimaryId);
            Assert.False(normal.IsDebug);

            var hp = normal.Props["health"];
            Assert.Contains("Combat", hp.Headers);
            Assert.Equal(14f, hp.Space);
            Assert.Equal("Current hit points", hp.Tooltip);
            Assert.Equal((0f, 100f), hp.Range);
            Assert.Equal("oldHp", hp.FormerlySerializedAs);
            Assert.Equal("Display HP", hp.InspectorName);

            Assert.Equal(1f, normal.Props["armor"].MinVal);
            Assert.Equal((2, 6), normal.Props["bio"].TextArea);
            Assert.Equal((false, true), normal.Props["glowColor"].ColorUsage);

            var flagsProp = normal.Props["abilities"];
            Assert.True((flagsProp.PropFlags & (1 << 3)) != 0, "Expected isFlagsEnum bit on [Flags] enum");
            var flagsObj = Assert.IsType<Dictionary<string, object?>>(flagsProp.Value);
            var enumVals = Assert.IsType<List<object?>>(flagsObj["enumValues"]);
            Assert.Contains(1L, enumVals);
            Assert.Contains(4L, enumVals);

            var refProp = normal.Props["payload"];
            Assert.True((refProp.PropFlags & (1 << 4)) != 0, "Expected isSerializeReference bit");
            Assert.Contains("E011FireballPayload", refProp.ManagedRefCur ?? "");

            Assert.False(normal.Props.ContainsKey("secretSeed"), "[HideInInspector] field should be hidden in Normal mode");

            // Debug mode: exposes [HideInInspector] & hidden native fields.
            var debug = DecodeUbp2(EditorGuiNativeBridge.ReadComponentPropertiesBytesForTests(new[] { comp.GetInstanceID() }, debugMode: true));
            Assert.True(debug.IsDebug);
            Assert.True(debug.Props.ContainsKey("secretSeed"), "[HideInInspector] field must appear in Debug mode");
            Assert.True((debug.Props["secretSeed"].PropFlags & (1 << 2)) != 0);
        }

        [Fact]
        public void MultiObject_MixedValuesDetectionAndMultiPropertySetInSingleUndoStep()
        {
            var goA = MakeGo("LightA");
            var goB = MakeGo("LightB");
            var lightA = goA.AddComponent<Light>();
            var lightB = goB.AddComponent<Light>();
            lightA.intensity = 1.0f;
            lightB.intensity = 3.5f;
            lightA.range = 12f;
            lightB.range = 12f;
            Undo.ClearAll();

            var decoded = DecodeUbp2(EditorGuiNativeBridge.ReadComponentPropertiesBytesForTests(
                new[] { lightA.GetInstanceID(), lightB.GetInstanceID() }, debugMode: false));
            Assert.Equal(2u, decoded.TargetCount);
            Assert.True((decoded.Props["m_Intensity"].PropFlags & (1 << 1)) != 0, "Differing intensity must be flagged mixed");
            Assert.True((decoded.Props["m_Range"].PropFlags & (1 << 1)) == 0, "Identical range must NOT be flagged mixed");

            // MultiPropertySet writes both lights in 1 Undo step
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                WriteStrList(w, CompHandle(lightA), CompHandle(lightB));
                WriteUtf8(w, "m_Intensity");
                w.Write((byte)3); // ValF64
                w.Write(2.25d);
                w.Write((byte)1); // has undo name
                WriteUtf8(w, "Edit Light Intensity");
            }
            var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpMultiPropertySet, ms.ToArray()));
            Assert.True(resp.Ok, resp.Err);
            Assert.Equal(2.25f, lightA.intensity, 3);
            Assert.Equal(2.25f, lightB.intensity, 3);

            // Single Undo restores BOTH differing values
            Undo.PerformUndo();
            Assert.Equal(1.0f, lightA.intensity, 3);
            Assert.Equal(3.5f, lightB.intensity, 3);
        }

        [Fact]
        public void ComponentReset_RestoresTrueUnityDefaultsAndCallsMonoBehaviourResetInOneUndo()
        {
            var go = MakeGo("ResetSubject");
            var cam = go.AddComponent<Camera>();
            var light = go.AddComponent<Light>();
            var beh = go.AddComponent<E011InspectorTestBehaviour>();

            cam.fieldOfView = 95f;
            cam.nearClipPlane = 4.5f;
            light.intensity = 7.5f;
            beh.health = 12f;
            Undo.ClearAll();

            // Reset Camera -> FOV == 60, near == 0.3
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStrList(w, CompHandle(cam));
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpComponentReset, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            Assert.Equal(60f, cam.fieldOfView, 3);
            Assert.Equal(0.3f, cam.nearClipPlane, 3);
            Undo.PerformUndo();
            Assert.Equal(95f, cam.fieldOfView, 3);
            Assert.Equal(4.5f, cam.nearClipPlane, 3);

            // Reset Light -> intensity == 1
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStrList(w, CompHandle(light));
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpComponentReset, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            Assert.Equal(1f, light.intensity, 3);
            Undo.PerformUndo();
            Assert.Equal(7.5f, light.intensity, 3);

            // Reset MonoBehaviour -> invokes Reset() method
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStrList(w, CompHandle(beh));
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpComponentReset, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            Assert.Equal(88f, beh.health, 3);
            Assert.True(beh.resetCallCount >= 1);
            Undo.PerformUndo();
            Assert.Equal(12f, beh.health, 3);
        }

        [Fact]
        public void ComponentCatalogGet_IncludesBuiltinsAndAddComponentMenuScriptsAndHidesEmptyMenu()
        {
            var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpComponentCatalogGet));
            Assert.True(resp.Ok, resp.Err);
            var root = Assert.IsType<Dictionary<string, object?>>(resp.Val);
            var items = Assert.IsType<List<object?>>(root["items"]);

            bool hasCamera = false;
            bool hasTestHero = false;
            bool hasHidden = false;
            foreach (var raw in items)
            {
                var item = Assert.IsType<Dictionary<string, object?>>(raw);
                string typeName = item["typeName"]?.ToString() ?? "";
                string menuPath = item["menuPath"]?.ToString() ?? "";
                if (typeName == "Camera") hasCamera = true;
                if (typeName == nameof(E011InspectorTestBehaviour))
                {
                    hasTestHero = true;
                    Assert.Equal("Gameplay/E011 Test Hero", menuPath);
                }
                if (typeName == nameof(E011HiddenMenuBehaviour))
                    hasHidden = true;
            }
            Assert.True(hasCamera, "Catalog must include built-in Camera");
            Assert.True(hasTestHero, "Catalog must include user MonoBehaviour with [AddComponentMenu]");
            Assert.False(hasHidden, "Catalog must exclude [AddComponentMenu(\"\")] components");
        }

        [Fact]
        public void ComponentPasteAsNew_ObjectIconSet_FindReferences_And_EditCollider_WorkOverBinaryFfi()
        {
            var srcGo = MakeGo("SrcLight");
            var dstGo = MakeGo("DstLight");
            var srcLight = srcGo.AddComponent<Light>();
            srcLight.intensity = 4.2f;
            Undo.ClearAll();

            // 1. Paste Component As New
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStrList(w, GoHandle(dstGo));
                    WriteUtf8(w, typeof(Light).FullName!);
                    w.Write((byte)1);
                    WriteUtf8(w, CompHandle(srcLight));
                    w.Write((byte)0); // ValNull fallback
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpComponentPasteAsNew, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            var pastedLight = dstGo.GetComponent<Light>();
            Assert.NotNull(pastedLight);
            Assert.Equal(4.2f, pastedLight!.intensity, 3);

            // 2. ObjectIconSet + ReadMultiTransformCore icon preset & StaticEditorFlags + axis-masked MultiTransformSet
            srcGo.transform.localPosition = new Vector3(1f, 2f, 3f);
            dstGo.transform.localPosition = new Vector3(1f, 9f, 3f);
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStrList(w, GoHandle(srcGo), GoHandle(dstGo));
                    w.Write(3); // Green label preset
                    w.Write((byte)0); // no custom assetPath
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpObjectIconSet, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            Assert.NotNull(EditorGUIUtility.GetIconForObject(srcGo));
            Assert.NotNull(EditorGUIUtility.GetIconForObject(dstGo));

            unsafe
            {
                int* ids = stackalloc int[2] { srcGo.GetInstanceID(), dstGo.GetInstanceID() };
                EditorGuiNativeBridge.NativeMultiTransformSnapshot snap;
                Assert.Equal(0, EditorGuiNativeBridge.ReadMultiTransformCore(ids, 2, &snap));
                Assert.Equal(1, snap.Valid);
                Assert.Equal(2, snap.PosMixed); // only Y differs (bit 1)
                Assert.Equal(3, snap.IconPresetId);
            }

            // Axis-masked TransformSet (update X only -> Y stays 2 and 9!)
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteUtf8(w, GoHandle(srcGo));
                    WriteUtf8(w, "local");
                    w.Write((byte)0); // position None
                    w.Write((byte)1); w.Write(7f); w.Write(0f); w.Write(0f); // local_position = (7, 0, 0)
                    w.Write((byte)0); // euler None
                    w.Write((byte)0); // local_euler None
                    w.Write((byte)0); // local_scale None
                    w.Write((byte)0); // undoName None
                    WriteStrList(w, GoHandle(dstGo)); // extraIds
                    w.Write((byte)1); // posMask = X only
                    w.Write((byte)0);
                    w.Write((byte)0);
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpTransformSet, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            Assert.Equal(7f, srcGo.transform.localPosition.x, 3);
            Assert.Equal(2f, srcGo.transform.localPosition.y, 3);
            Assert.Equal(7f, dstGo.transform.localPosition.x, 3);
            Assert.Equal(9f, dstGo.transform.localPosition.y, 3);

            // 3. StaticEditorFlags recursive children update
            var childGo = MakeGo("Child");
            childGo.transform.SetParent(srcGo.transform, false);
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteUtf8(w, GoHandle(srcGo));
                    w.Write((byte)0); // name
                    w.Write((byte)0); // active
                    w.Write((byte)0); // tag
                    w.Write((byte)0); // layer
                    w.Write((byte)0); // isStatic
                    w.Write((byte)0); // parentMode
                    w.Write((byte)0); // worldStays
                    w.Write((byte)0); // siblingIdx
                    w.Write((byte)0); // undoName
                    WriteStrList(w);  // extraIds
                    w.Write(1u | 4u); // ContributeGI | BatchingStatic
                    w.Write(0u);
                    w.Write((byte)1); // applyToChildren = true
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectModify, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            Assert.Equal(5u, srcGo.m_StaticEditorFlags);
            Assert.Equal(5u, childGo.m_StaticEditorFlags);

            // 4. FindReferencesInScene
            var refHolder = MakeGo("RefHolder");
            var holderComp = refHolder.AddComponent<E011InspectorTestBehaviour>();
            holderComp.linkedTarget = srcLight;
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteUtf8(w, CompHandle(srcLight));
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpFindReferencesInScene, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
                var obj = Assert.IsType<Dictionary<string, object?>>(resp.Val);
                Assert.Equal(1L, obj["count"]);
            }

            // 5. ColliderEditSet toggles EditModeView.EditingCollider
            var box = srcGo.AddComponent<BoxCollider>();
            Selection.activeGameObject = srcGo;
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    w.Write((byte)1);
                    WriteUtf8(w, CompHandle(box));
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpColliderEditSet, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            Assert.Same(box, EditModeView.EditingCollider);

            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    w.Write((byte)0);
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpColliderEditSet, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }
            Assert.Null(EditModeView.EditingCollider);
        }

        [Fact]
        public void Ubp2_EnumValuesAlignWithSortedEnumNamesForOutOfOrderAndUlongBit63Enums()
        {
            var go = MakeGo("EnumAlignGo");
            var comp = go.AddComponent<E011EnumAlignmentBehaviour>();
            var bytes = EditorGuiNativeBridge.ReadComponentPropertiesBytesForTests(new[] { comp.GetInstanceID() }, debugMode: false);
            var decoded = DecodeUbp2(bytes);

            var ooo = decoded.Props["outOfOrderFlags"];
            Assert.True((ooo.PropFlags & (1 << 3)) != 0, "Expected isEnumFlags bit on outOfOrderFlags");
            var oooDict = Assert.IsType<Dictionary<string, object?>>(ooo.Value);
            var oooNames = Assert.IsType<List<object?>>(oooDict["enumNames"]);
            var oooVals = Assert.IsType<List<object?>>(oooDict["enumValues"]);
            Assert.Equal(oooNames.Count, oooVals.Count);
            // Serialized order sorts by signed int ascending: Everything (-1), None (0), Alpha (1), Beta (2), Gamma (4).
            Assert.Equal(new object?[] { "Everything", "None", "Alpha", "Beta", "Gamma" }, oooNames);
            Assert.Equal(new object?[] { -1L, 0L, 1L, 2L, 4L }, oooVals);

            var ul = decoded.Props["ulongFlags"];
            Assert.True((ul.PropFlags & (1 << 3)) != 0, "Expected isEnumFlags bit on ulongFlags");
            var ulDict = Assert.IsType<Dictionary<string, object?>>(ul.Value);
            var ulNames = Assert.IsType<List<object?>>(ulDict["enumNames"]);
            var ulVals = Assert.IsType<List<object?>>(ulDict["enumValues"]);
            Assert.Equal(ulNames.Count, ulVals.Count);
            for (int i = 0; i < ulNames.Count; i++)
            {
                string n = Assert.IsType<string>(ulNames[i]);
                long v = Assert.IsType<long>(ulVals[i]);
                long expected = n switch
                {
                    "None" => 0L,
                    "Low" => 1L,
                    "HighBit" => unchecked((long)(1UL << 63)),
                    _ => throw new Xunit.Sdk.XunitException($"Unexpected enum name {n}")
                };
                Assert.Equal(expected, v);
            }
        }

        [Fact]
        public void OpComponentReset_DoesNotInvokeLifecycleOnScratchExecuteAlwaysBehaviour()
        {
            var go = MakeGo("ExecuteAlwaysGo");
            var comp = go.AddComponent<E011ExecuteAlwaysResetBehaviour>();
            comp.power = 99f;

            // Reset counters after adding the real component so we only observe the reset operation.
            E011ExecuteAlwaysResetBehaviour.AwakeCalls = 0;
            E011ExecuteAlwaysResetBehaviour.OnEnableCalls = 0;

            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStrList(w, CompHandle(comp));
                }
                var resp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpComponentReset, ms.ToArray()));
                Assert.True(resp.Ok, resp.Err);
            }

            Assert.Equal(10f, comp.power);
            Assert.Equal(0, E011ExecuteAlwaysResetBehaviour.AwakeCalls);
            Assert.Equal(0, E011ExecuteAlwaysResetBehaviour.OnEnableCalls);
        }
    }
}
