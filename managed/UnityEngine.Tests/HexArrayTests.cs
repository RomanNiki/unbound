using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Video;
using Xunit;

namespace UnityEngine.Tests
{
    public class HexArrayTests
    {
        enum Cell { A = 1, B = 2, C = 5 }
        enum Small : byte { X = 1, Y = 7 }

        class HexCollectionHolder : MonoBehaviour
        {
            public byte[] bytes;
            public sbyte[] sbytes;
            public bool[] bools;
            public short[] shorts;
            public ushort[] ushorts;
            public int[] ints;
            public uint[] uints;
            public long[] longs;
            public ulong[] ulongs;
            public List<int> intList;
            public Small[] smallEnums;
            public Cell[] cellEnums;
        }

        sealed class NullResolver : IReferenceResolver
        {
            public Object Resolve(ObjectRef reference, Type expected) => null;
        }

        [Fact]
        public void EnumsUseTheirUnderlyingSize()
        {
            var cells = (Cell[])BuiltinReaders.HexArray("010000000500000002000000", typeof(Cell));
            Assert.Equal(new[] { Cell.A, Cell.C, Cell.B }, cells);
            var small = (Small[])BuiltinReaders.HexArray("0107", typeof(Small));
            Assert.Equal(new[] { Small.X, Small.Y }, small);
        }

        [Serializable]
        class GenericEnumMap<TKey, TValue> : ISerializationCallbackReceiver
        {
            [SerializeField] private List<TKey> keysList = new List<TKey>();
            [SerializeField] private List<TValue> valuesList = new List<TValue>();
            public Dictionary<TKey, TValue> Map = new Dictionary<TKey, TValue>();
            public void OnBeforeSerialize() { }
            public void OnAfterDeserialize()
            {
                Map = new Dictionary<TKey, TValue>();
                for (int i = 0; i < keysList.Count && i < valuesList.Count; i++)
                    Map[keysList[i]] = valuesList[i];
            }
        }

        [Serializable]
        class CellNameMap : GenericEnumMap<Cell, string> { }

        class EnumMapHolder : MonoBehaviour
        {
            [SerializeField] public CellNameMap settings;
        }

        [Fact]
        public void UntypedHexArrayDecodesEnumsIntoObjectArrayWithoutAllocatingEnumArray()
        {
            var boxed = BuiltinReaders.HexArray("010000000500000002000000", typeof(Cell), typedArray: false);
            Assert.IsType<object[]>(boxed);
            Assert.Equal(new object[] { Cell.A, Cell.C, Cell.B }, (object[])boxed);

            var smallBoxed = BuiltinReaders.HexArray("0107", typeof(Small), typedArray: false);
            Assert.IsType<object[]>(smallBoxed);
            Assert.Equal(new object[] { Small.X, Small.Y }, (object[])smallBoxed);

            var go = new GameObject("MapHost");
            try
            {
                var holder = go.AddComponent<EnumMapHolder>();
                var body = Map(
                    ("settings", Map(
                        ("keysList", Scalar("0100000005000000")),
                        ("valuesList", Seq(Scalar("first"), Scalar("fifth"))))));
                new YamlReader(new NullResolver()).ReadScriptObject(holder, body);
                Assert.NotNull(holder.settings);
                Assert.Equal("first", holder.settings.Map[Cell.A]);
                Assert.Equal("fifth", holder.settings.Map[Cell.C]);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void CharsAreTwoBytes()
        {
            var chars = (char[])BuiltinReaders.HexArray("41004200", typeof(char));
            Assert.Equal(new[] { 'A', 'B' }, chars);
        }

        static YNode Scalar(string s) => new YNode { Kind = YKind.Scalar, Scalar = s };
        static YNode Map(params (string K, YNode V)[] entries)
        {
            var keys = new string[entries.Length];
            var vals = new YNode[entries.Length];
            for (int i = 0; i < entries.Length; i++) (keys[i], vals[i]) = entries[i];
            return new YNode { Kind = YKind.Map, Keys = keys, Values = vals };
        }
        static YNode Seq(params YNode[] items) => new YNode { Kind = YKind.Seq, Items = items };

        [Fact]
        public void HexArrayWithOpsPreservesBaseElementsAcrossGrowShrinkAndNestedEdits()
        {
            // 05df62fb = -77406459 (little-endian int32).
            var node = Map(
                ("__unbound_hex", Scalar("05df62fb")),
                ("ops", Seq(
                    Map(("size", Scalar("2"))),
                    Map(("index", Scalar("1")), ("value", Scalar("456875869"))),
                    Map(("size", Scalar("3"))),
                    Map(("index", Scalar("2")), ("value", Scalar("777")))
                ))
            );
            Assert.True(BuiltinReaders.IsHexOpLog(node));
            var list = BuiltinReaders.HexArrayWithOps(node, typeof(int), v => v.AsInt());
            Assert.Equal(new object[] { -77406459, 456875869, 777 }, list);

            // Shrink to 0 then grow to 2 fills with default(T) (0).
            var zeroThenGrow = Map(
                ("__unbound_hex", Scalar("0100000002000000")),
                ("ops", Seq(
                    Map(("size", Scalar("0"))),
                    Map(("size", Scalar("2"))),
                    Map(("index", Scalar("1")), ("value", Scalar("9")))
                ))
            );
            var list2 = BuiltinReaders.HexArrayWithOps(zeroThenGrow, typeof(int), v => v.AsInt());
            Assert.Equal(new object[] { 0, 9 }, list2);

            // Byte enum array with in-place edit (no size op).
            var enumNode = Map(
                ("__unbound_hex", Scalar("0107")),
                ("ops", Seq(
                    Map(("index", Scalar("0")), ("value", Scalar("7")))
                ))
            );
            var enumList = BuiltinReaders.HexArrayWithOps(enumNode, typeof(Small), v => (Small)(byte)v.AsInt());
            Assert.Equal(new object[] { Small.Y, Small.Y }, enumList);

            // Out-of-bounds index ops are ignored and never grow the array (Unity 6000.0.71f1,
            // tests/projects/prefabarrayoverride).
            var oobNode = Map(
                ("__unbound_hex", Scalar("0a000000")),
                ("ops", Seq(
                    Map(("index", Scalar("3")), ("value", Scalar("99")))
                ))
            );
            var oobList = BuiltinReaders.HexArrayWithOps(oobNode, typeof(int), v => v.AsInt());
            Assert.Equal(new object[] { 10 }, oobList);

            // Growing fills unoverridden slots with default(T) rather than copying the last element,
            // and negative size ops are ignored.
            var growAndNegNode = Map(
                ("__unbound_hex", Scalar("0a00000014000000")),
                ("ops", Seq(
                    Map(("size", Scalar("-2"))),
                    Map(("size", Scalar("4"))),
                    Map(("index", Scalar("2")), ("value", Scalar("30"))),
                    Map(("index", Scalar("5")), ("value", Scalar("99")))
                ))
            );
            var growList = BuiltinReaders.HexArrayWithOps(growAndNegNode, typeof(int), v => v.AsInt());
            Assert.Equal(new object[] { 10, 20, 30, 0 }, growList);
        }

        [Fact]
        public void ReadFieldsHandlesHexOpLogsForAllPrimitiveWidthsAndLists()
        {
            var go = new GameObject("hex-collection-test");
            try
            {
                var h = go.AddComponent<HexCollectionHolder>();
                var body = Map(
                    ("bytes", Map(("__unbound_hex", Scalar("0a14")), ("ops", Seq(Map(("size", Scalar("3"))), Map(("index", Scalar("2")), ("value", Scalar("30"))))))),
                    ("sbytes", Map(("__unbound_hex", Scalar("fb")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("12"))))))),
                    ("bools", Map(("__unbound_hex", Scalar("0100")), ("ops", Seq(Map(("size", Scalar("3"))), Map(("index", Scalar("2")), ("value", Scalar("1"))))))),
                    ("shorts", Map(("__unbound_hex", Scalar("85ff")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("456"))))))),
                    ("ushorts", Map(("__unbound_hex", Scalar("e803")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("2000"))))))),
                    ("ints", Map(("__unbound_hex", Scalar("05df62fb")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("456875869"))))))),
                    ("uints", Map(("__unbound_hex", Scalar("01000000")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("4000000000"))))))),
                    ("longs", Map(("__unbound_hex", Scalar("ffffffffffffffff")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("5000000000"))))))),
                    ("ulongs", Map(("__unbound_hex", Scalar("0100000000000000")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("9000000000"))))))),
                    ("intList", Map(("__unbound_hex", Scalar("64000000c8000000")), ("ops", Seq(Map(("size", Scalar("3"))), Map(("index", Scalar("2")), ("value", Scalar("300"))))))),
                    ("smallEnums", Map(("__unbound_hex", Scalar("01")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("7"))))))),
                    ("cellEnums", Map(("__unbound_hex", Scalar("01000000")), ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("5")))))))
                );
                new YamlReader(new NullResolver()).ReadScriptObject(h, body);
                Assert.Equal(new byte[] { 10, 20, 30 }, h.bytes);
                Assert.Equal(new sbyte[] { -5, 12 }, h.sbytes);
                Assert.Equal(new[] { true, false, true }, h.bools);
                Assert.Equal(new short[] { -123, 456 }, h.shorts);
                Assert.Equal(new ushort[] { 1000, 2000 }, h.ushorts);
                Assert.Equal(new[] { -77406459, 456875869 }, h.ints);
                Assert.Equal(new uint[] { 1u, 4000000000u }, h.uints);
                Assert.Equal(new[] { -1L, 5000000000L }, h.longs);
                Assert.Equal(new[] { 1UL, 9000000000UL }, h.ulongs);
                Assert.Equal(new List<int> { 100, 200, 300 }, h.intList);
                Assert.Equal(new[] { Small.X, Small.Y }, h.smallEnums);
                Assert.Equal(new[] { Cell.A, Cell.C }, h.cellEnums);
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Fact]
        public void ClothReadIndicesSupportsHexOpLogAndSequence()
        {
            var go = new GameObject("cloth-hex-test");
            try
            {
                var cloth = go.AddComponent<Cloth>();
                var opLog = Map(
                    ("m_SelfAndInterCollisionIndices", Map(
                        ("__unbound_hex", Scalar("01000000")),
                        ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("7")))))
                    )),
                    ("m_VirtualParticleIndices", Seq(Scalar("3"), Scalar("9")))
                );
                cloth.ReadSerialized(opLog, new NullResolver());
                var selfIndices = new List<uint>();
                cloth.GetSelfAndInterCollisionIndices(selfIndices);
                Assert.Equal(new List<uint> { 1u, 7u }, selfIndices);
                var virtIndices = new List<uint>();
                cloth.GetVirtualParticleIndices(virtIndices);
                Assert.Equal(new List<uint> { 3u, 9u }, virtIndices);
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Fact]
        public void VideoPlayerReadAudioTracksSupportsHexOpLogSequenceAndInvalidHexFallback()
        {
            var go = new GameObject("video-hex-test");
            try
            {
                var vp = go.AddComponent<VideoPlayer>();
                // Hex op log preserving track 0 while overriding track 1.
                var opLog = Map(
                    ("m_EnabledAudioTracks", Map(
                        ("__unbound_hex", Scalar("01")),
                        ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("0")))))
                    )),
                    ("m_DirectAudioMutes", Map(
                        ("__unbound_hex", Scalar("00")),
                        ("ops", Seq(Map(("size", Scalar("2"))), Map(("index", Scalar("1")), ("value", Scalar("1")))))
                    ))
                );
                vp.ReadSerialized(opLog, new NullResolver());
                Assert.True(vp.IsAudioTrackEnabled(0));
                Assert.False(vp.IsAudioTrackEnabled(1));
                Assert.False(vp.GetDirectAudioMute(0));
                Assert.True(vp.GetDirectAudioMute(1));

                // YKind.Seq form.
                var seqBody = Map(
                    ("m_EnabledAudioTracks", Seq(Scalar("0"), Scalar("1"))),
                    ("m_DirectAudioMutes", Seq(Scalar("1"), Scalar("0")))
                );
                vp.ReadSerialized(seqBody, new NullResolver());
                Assert.False(vp.IsAudioTrackEnabled(0));
                Assert.True(vp.IsAudioTrackEnabled(1));
                Assert.True(vp.GetDirectAudioMute(0));
                Assert.False(vp.GetDirectAudioMute(1));

                // Invalid hex preserves original defaults: enabled defaults true, mute defaults false.
                var badHex = Map(
                    ("m_EnabledAudioTracks", Scalar("ZZ")),
                    ("m_DirectAudioMutes", Scalar("ZZ"))
                );
                vp.ReadSerialized(badHex, new NullResolver());
                Assert.True(vp.IsAudioTrackEnabled(0));
                Assert.False(vp.GetDirectAudioMute(0));
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Serializable]
        struct CompositeStructSlot
        {
            public int id;
            public string label;
            public Vector3[] points;
            public List<int> tags;
        }

        [Serializable]
        class CompositeClassSlot
        {
            public string name;
            public int[] ids;
        }

        class CompositeArrayHolder : MonoBehaviour
        {
            public CompositeStructSlot[] structs;
            public CompositeClassSlot[] classes;
        }

        [Fact]
        public void NullCompositeArrayElementsRunFillMissingForStringsAndNestedCollections()
        {
            var go = new GameObject("null-composite-slot-test");
            try
            {
                var h = go.AddComponent<CompositeArrayHolder>();
                var body = Map(
                    ("structs", Seq(
                        Map(("id", Scalar("10")), ("label", Scalar("a")), ("points", Seq(Map(("x", Scalar("1"))))), ("tags", Seq(Scalar("5")))),
                        Map(("id", Scalar("20"))),
                        YNode.Null
                    )),
                    ("classes", Seq(
                        Map(("name", Scalar("first")), ("ids", Seq(Scalar("7")))),
                        YNode.Null
                    ))
                );
                new YamlReader(new NullResolver()).ReadScriptObject(h, body);
                Assert.Equal(3, h.structs.Length);
                Assert.Equal(20, h.structs[1].id);
                Assert.Equal("", h.structs[1].label);
                Assert.NotNull(h.structs[1].points);
                Assert.Empty(h.structs[1].points);
                Assert.NotNull(h.structs[1].tags);
                Assert.Empty(h.structs[1].tags);

                // Unoverridden YNode.Null slot from Array.size growth gets empty string & non-null empty collections.
                Assert.Equal(0, h.structs[2].id);
                Assert.Equal("", h.structs[2].label);
                Assert.NotNull(h.structs[2].points);
                Assert.Empty(h.structs[2].points);
                Assert.NotNull(h.structs[2].tags);
                Assert.Empty(h.structs[2].tags);

                Assert.Equal(2, h.classes.Length);
                Assert.NotNull(h.classes[1]);
                Assert.Equal("", h.classes[1].name);
                Assert.NotNull(h.classes[1].ids);
                Assert.Empty(h.classes[1].ids);
            }
            finally { Object.DestroyImmediate(go); }
        }
    }
}
