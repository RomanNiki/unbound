using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public enum SavedMood { Calm, Busy = 5, Late = -3 }

    [Serializable]
    public struct SavedPair
    {
        public int key;
        public float value;
    }

    [Serializable]
    public class SavedNested
    {
        public string title;
        public List<SavedPair> pairs = new List<SavedPair>();
    }

    /// <summary>The fields of tests/projects/scenesave's Kinds, in its order.</summary>
    public class SavedKinds : ScriptableObject
    {
        public List<float> floats = new List<float>();
        public bool[] flags = Array.Empty<bool>();
        public List<SavedMood> moods = new List<SavedMood>();
        public long[] longs = Array.Empty<long>();
        public byte[] bytes = Array.Empty<byte>();
        public List<double> doubles = new List<double>();
        public List<Vector3> points = new List<Vector3>();
        public List<SavedPair> pairs = new List<SavedPair>();
        public SavedNested nested = new SavedNested();
        public List<SavedNested> nestedList = new List<SavedNested>();
        public SavedMood mood;
        public uint unsigned;
        public short small;
        public char letter = 'a';
        public Matrix4x4 matrix = Matrix4x4.identity;
        public AnimationCurve curve = new AnimationCurve();
        public Gradient gradient = new Gradient();
        public RectOffset padding = new RectOffset();
        public Rect area;
        public LayerMask layers;
        public Bounds bounds;
        public Quaternion turn = Quaternion.identity;
        public Vector2Int cell;
        public Hash128 hash;
        public Color32 shade;
        public string multiline;
        public string empty = "";
        public List<string> texts = new List<string>();
    }

    [Serializable]
    public class SavedShape
    {
        public string name;
    }

    [Serializable]
    public class SavedCircle : SavedShape
    {
        public float radius;
    }

    [Serializable]
    public class SavedBox : SavedShape
    {
        public Vector2 size;
        [SerializeReference] public SavedShape inner;
    }

    /// <summary>tests/projects/scenesave's Graph: [SerializeReference] fields.</summary>
    public class SavedGraph : ScriptableObject
    {
        [SerializeReference] public SavedShape main;
        [SerializeReference] public List<SavedShape> shapes = new List<SavedShape>();
        [SerializeReference] public SavedShape empty;
        public int after = 1;
    }

    /// <summary>
    /// Unity's text serialization as the Unity 6000.0.71f1 Editor writes it when it saves a scene or
    /// an asset (tests/projects/scenesave; the text below is the Editor's own for the probe's Kinds):
    /// number layouts, string quoting, hex arrays of integers, booleans and enums, the block layouts
    /// of built-in values, and [SerializeReference] graphs with their references block.
    /// </summary>
    public class SceneSaveWriterTests
    {
        const string EditorKinds = """
  floats:
  - 0.5
  - -0.00001
  - 3.4028235e+38
  - 100000
  - 1000000
  - 10000000
  - 100000000
  - 1e+9
  - 1e+15
  - 1e+16
  - 1e+17
  - 123456790
  - 1234567.9
  - 16777216
  - 0.0001
  - 0.000001
  - 0.00000001
  - 0.000000001
  - 1e-10
  - 0.000000015
  - 1e-15
  - 1e-16
  - 1e-30
  - 1.1754944e-38
  - 1e-45
  - Infinity
  - -Infinity
  - NaN
  - 3.4028235e+38
  - 1e-45
  flags: 010001
  moods: 05000000fdffffff
  longs: ffffffffffffffff0000000000010000
  bytes: 000fff
  doubles:
  - 0.1
  - 1e-300
  - 100000
  - 10000000000
  - 1000000000000000
  - 10000000000000000
  - 1e+17
  - 1e+20
  - 1e+21
  - 1e+22
  - 1.2345678901234568e+17
  - 0.00001
  - 0.0000001
  - 0.00000001
  - 0.0000000001
  - 0.0000000000000001
  - 0.00000000000000001
  - 0.30000000000000004
  - 1.7976931348623157e+308
  - 5e-324
  - NaN
  - -Infinity
  points:
  - {x: 1, y: 2, z: 3}
  pairs:
  - key: 1
    value: 0.25
  - key: 2
    value: -4
  nested:
    title: inner
    pairs:
    - key: 3
      value: 1
  nestedList:
  - title: first
    pairs: []
  - title: 
    pairs: []
  mood: -3
  unsigned: 4000000000
  small: -7
  letter: 90
  matrix:
    e00: 0.8434933
    e01: -0.83682406
    e02: 0.16841204
    e03: 1
    e10: 0.49240386
    e11: 1.7057371
    e12: -0.08682408
    e13: 2
    e20: -0.21461019
    e21: 0.62464905
    e22: 0.4627083
    e23: 3
    e30: 0
    e31: 0
    e32: 0
    e33: 1
  curve:
    serializedVersion: 2
    m_Curve:
    - serializedVersion: 3
      time: 0
      value: 0
      inSlope: 0
      outSlope: 1
      tangentMode: 0
      weightedMode: 0
      inWeight: 0
      outWeight: 0
    - serializedVersion: 3
      time: 1
      value: 2
      inSlope: 0.5
      outSlope: 0.5
      tangentMode: 0
      weightedMode: 3
      inWeight: 0.2
      outWeight: 0.4
    m_PreInfinity: 2
    m_PostInfinity: 1
    m_RotationOrder: 4
  gradient:
    serializedVersion: 2
    key0: {r: 1, g: 0, b: 0, a: 1}
    key1: {r: 0, g: 0, b: 1, a: 0.5}
    key2: {r: 0, g: 0, b: 0, a: 0}
    key3: {r: 0, g: 0, b: 0, a: 0}
    key4: {r: 0, g: 0, b: 0, a: 0}
    key5: {r: 0, g: 0, b: 0, a: 0}
    key6: {r: 0, g: 0, b: 0, a: 0}
    key7: {r: 0, g: 0, b: 0, a: 0}
    ctime0: 0
    ctime1: 49151
    ctime2: 0
    ctime3: 0
    ctime4: 0
    ctime5: 0
    ctime6: 0
    ctime7: 0
    atime0: 0
    atime1: 65535
    atime2: 0
    atime3: 0
    atime4: 0
    atime5: 0
    atime6: 0
    atime7: 0
    m_Mode: 0
    m_ColorSpace: -1
    m_NumColorKeys: 2
    m_NumAlphaKeys: 2
  padding:
    m_Left: 1
    m_Right: 2
    m_Top: 3
    m_Bottom: 4
  area:
    serializedVersion: 2
    x: 0.5
    y: 1
    width: 10
    height: 20
  layers:
    serializedVersion: 2
    m_Bits: 33
  bounds:
    m_Center: {x: 1, y: 1, z: 1}
    m_Extent: {x: 1, y: 2, z: 3}
  turn: {x: 0, y: 0.70710677, z: 0, w: 0.70710677}
  cell: {x: -3, y: 4}
  hash:
    serializedVersion: 2
    Hash: d92598d9617fba07c8a8b1a37c69350a
  shade:
    serializedVersion: 2
    rgba: 673059850
  multiline: 'line one

    line two: "quoted"'
  empty: 
  texts:
  - "tab\there"
  - ' lead'
  - 'trail '
  - '#hash'
  - '- dash'
  - -dash
  - '{brace}'
  - '[x]'
  - yes
  - no
  - null
  - ~
  - 123
  - 1.5
  - true
  - a:b
  - 'a: b'
  - a #b
  - a#b
  - it's
  - '"dq"'
  - '@at'
  - '`tick'
  - '%pct'
  - '&amp'
  - '*star'
  - '!bang'
  - '|pipe'
  - '>gt'
  - ?q
  - ',comma'
  - 'end:'
  - "\xE9t\xE9"
  - "\u4E2D"
  - "cr\rlf"
  - 'two


    lines'
  - 
  - "x\x01y"
  - back\slash
  - 'trailing

'

""";

        static SavedKinds Kinds()
        {
            var kinds = ScriptableObject.CreateInstance<SavedKinds>();
            kinds.floats = new List<float> { 0.5f, -1e-5f, 3.4028235e38f, 1e5f, 1e6f, 1e7f, 1e8f, 1e9f, 1e15f, 1e16f, 1e17f, 123456789f, 1234567.9f, 16777216f, 1e-4f, 1e-6f, 1e-8f, 1e-9f, 1e-10f, 1.5e-8f, 1e-15f, 1e-16f, 1e-30f, 1.17549435e-38f, 1e-45f, float.PositiveInfinity, float.NegativeInfinity, float.NaN, float.MaxValue, float.Epsilon };
            kinds.flags = new[] { true, false, true };
            kinds.moods = new List<SavedMood> { SavedMood.Busy, SavedMood.Late };
            kinds.longs = new[] { -1L, 1L << 40 };
            kinds.bytes = new byte[] { 0, 15, 255 };
            kinds.doubles = new List<double> { 0.1, 1e-300, 1e5, 1e10, 1e15, 1e16, 1e17, 1e20, 1e21, 1e22, 123456789012345678, 1e-5, 1e-7, 1e-8, 1e-10, 1e-16, 1e-17, 0.1 + 0.2, double.MaxValue, double.Epsilon, double.NaN, double.NegativeInfinity };
            kinds.points = new List<Vector3> { new Vector3(1f, 2f, 3f) };
            kinds.pairs = new List<SavedPair> { new SavedPair { key = 1, value = 0.25f }, new SavedPair { key = 2, value = -4f } };
            kinds.nested = new SavedNested { title = "inner", pairs = new List<SavedPair> { new SavedPair { key = 3, value = 1f } } };
            kinds.nestedList = new List<SavedNested> { new SavedNested { title = "first" }, new SavedNested() };
            kinds.mood = SavedMood.Late;
            kinds.unsigned = 4000000000u;
            kinds.small = -7;
            kinds.letter = 'Z';
            // The Editor's TRS and Euler results, so the test is about their text, not the arithmetic.
            var m = new Matrix4x4();
            float[] e = { 0.8434933f, -0.83682406f, 0.16841204f, 1f, 0.49240386f, 1.7057371f, -0.08682408f, 2f, -0.21461019f, 0.62464905f, 0.4627083f, 3f, 0f, 0f, 0f, 1f };
            for (int i = 0; i < 16; i++) m[i / 4, i % 4] = e[i];
            kinds.matrix = m;
            kinds.curve = new AnimationCurve(new Keyframe(0f, 0f, 0f, 1f), new Keyframe(1f, 2f, 0.5f, 0.5f) { weightedMode = WeightedMode.Both, inWeight = 0.2f, outWeight = 0.4f });
            kinds.curve.postWrapMode = WrapMode.Loop;
            kinds.gradient = new Gradient();
            kinds.gradient.SetKeys(new[] { new GradientColorKey(Color.red, 0f), new GradientColorKey(Color.blue, 0.75f) }, new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0.5f, 1f) });
            kinds.padding = new RectOffset(1, 2, 3, 4);
            kinds.area = new Rect(0.5f, 1f, 10f, 20f);
            kinds.layers = 1 << 5 | 1;
            kinds.bounds = new Bounds(new Vector3(1f, 1f, 1f), new Vector3(2f, 4f, 6f));
            kinds.turn = new Quaternion(0f, 0.70710677f, 0f, 0.70710677f);
            kinds.cell = new Vector2Int(-3, 4);
            kinds.hash = Hash128.Parse("d92598d9617fba07c8a8b1a37c69350a");
            kinds.shade = new Color32(10, 20, 30, 40);
            kinds.multiline = "line one\nline two: \"quoted\"";
            kinds.texts = new List<string> { "tab\there", " lead", "trail ", "#hash", "- dash", "-dash", "{brace}", "[x]", "yes", "no", "null", "~", "123", "1.5", "true", "a:b", "a: b", "a #b", "a#b", "it's", "\"dq\"", "@at", "`tick", "%pct", "&amp", "*star", "!bang", "|pipe", ">gt", "?q", ",comma", "end:", "\u00e9t\u00e9", "\u4e2d", "cr\rlf", "two\n\nlines", "", "x\u0001y", "back\\slash", "trailing\n" };
            return kinds;
        }

        static string Fields(string document)
        {
            int start = document.IndexOf("m_EditorClassIdentifier: \n", StringComparison.Ordinal);
            return document.Substring(start + "m_EditorClassIdentifier: \n".Length);
        }

        [Fact]
        public void ValuesAreWrittenAsTheEditorWritesThem()
        {
            var kinds = Kinds();
            try
            {
                Assert.Equal(EditorKinds, Fields(UnityYamlWriter.Write(new Object[] { kinds })));
            }
            finally { Object.DestroyImmediate(kinds); }
        }

        [Fact]
        public void WrittenValuesReadBackAsThemselves()
        {
            var kinds = Kinds();
            var copy = ScriptableObject.CreateInstance<SavedKinds>();
            try
            {
                var text = UnityYamlWriter.Write(new Object[] { kinds });
                new YamlReader(null).ReadScriptObject(copy, UnityYamlText.Parse(text)[0].Body.ToNode());
                Assert.Equal(kinds.floats, copy.floats);
                Assert.Equal(kinds.doubles, copy.doubles);
                Assert.Equal(kinds.flags, copy.flags);
                Assert.Equal(kinds.moods, copy.moods);
                Assert.Equal(kinds.longs, copy.longs);
                Assert.Equal(kinds.texts, copy.texts);
                Assert.Equal(kinds.multiline, copy.multiline);
                Assert.Equal(kinds.matrix, copy.matrix);
                Assert.Equal(kinds.curve.keys.Length, copy.curve.keys.Length);
                Assert.Equal(WrapMode.Loop, copy.curve.postWrapMode);
                Assert.Equal(kinds.gradient.colorKeys[1].time, copy.gradient.colorKeys[1].time, 4);
                Assert.Equal(kinds.hash, copy.hash);
                Assert.Equal(kinds.shade, copy.shade);
                Assert.Equal(kinds.bounds, copy.bounds);
            }
            finally
            {
                Object.DestroyImmediate(kinds);
                Object.DestroyImmediate(copy);
            }
        }

        [Theory]
        [InlineData(1e8f, "100000000")]
        [InlineData(1e9f, "1e+9")]
        [InlineData(123456789f, "123456790")]
        [InlineData(1e-9f, "0.000000001")]
        [InlineData(1e-10f, "1e-10")]
        [InlineData(1.5e-8f, "0.000000015")]
        [InlineData(-0f, "-0")]
        [InlineData(-2.5f, "-2.5")]
        [InlineData(3.4028235e38f, "3.4028235e+38")]
        [InlineData(1.17549435e-38f, "1.1754944e-38")]
        public void FloatsUseAnExponentOutsideTheirPrecision(float value, string text) => Assert.Equal(text, FloatText.Format(value));

        [Theory]
        [InlineData(1e16, "10000000000000000")]
        [InlineData(1e17, "1e+17")]
        [InlineData(1e-17, "0.00000000000000001")]
        [InlineData(1e-300, "1e-300")]
        [InlineData(123456789012345678.0, "1.2345678901234568e+17")]
        [InlineData(5e-324, "5e-324")]
        public void DoublesUseAnExponentOutsideTheirPrecision(double value, string text) => Assert.Equal(text, FloatText.Format(value));

        [Fact]
        public void LongPlainStringsContinueAtTheIndentation()
        {
            var words = string.Join(" ", new string[20]).Replace(" ", "word ").Trim();
            var text = UnityYamlWriter.Scalar(words, 8, 4);
            Assert.Contains("\n    word", text);
            Assert.DoesNotContain("\n", UnityYamlWriter.Scalar("short words only", 8, 4));
            // Where a value cannot span lines (a flow map) a line break is escaped.
            Assert.Equal("\"a\\nb\"", UnityYamlWriter.Scalar("a\nb"));
        }

        static string Rids(string text) => Regex.Replace(text, @"rid: (\d+)", m => "rid: R");

        static SavedGraph Graph()
        {
            var graph = ScriptableObject.CreateInstance<SavedGraph>();
            var shared = new SavedCircle { name = "shared", radius = 0.5f };
            graph.main = new SavedBox { name = "box", size = new Vector2(1f, 2f), inner = shared };
            graph.shapes = new List<SavedShape> { shared, shared, null, new SavedBox { name = "b2" } };
            return graph;
        }

        [Fact]
        public void ManagedReferencesAreWrittenWithTheirReferencesBlock()
        {
            var graph = Graph();
            try
            {
                var text = Fields(UnityYamlWriter.Write(new Object[] { graph }));
                var asm = typeof(SavedGraph).Assembly.GetName().Name;
                Assert.Equal($@"  main:
    rid: R
  shapes:
  - rid: R
  - rid: R
  - rid: -2
  - rid: R
  empty:
    rid: -2
  after: 1
  references:
    version: 2
    RefIds:
    - rid: -2
      type: {{class: , ns: , asm: }}
    - rid: R
      type: {{class: SavedBox, ns: UnityEngine.Tests, asm: {asm}}}
      data:
        name: box
        size: {{x: 1, y: 2}}
        inner:
          rid: R
    - rid: R
      type: {{class: SavedCircle, ns: UnityEngine.Tests, asm: {asm}}}
      data:
        name: shared
        radius: 0.5
    - rid: R
      type: {{class: SavedBox, ns: UnityEngine.Tests, asm: {asm}}}
      data:
        name: b2
        size: {{x: 0, y: 0}}
        inner:
          rid: -2
".Replace("\r", ""), Rids(text));
                // The shared node has one id, the others theirs, in the order they are first written.
                var ids = Regex.Matches(text, @"rid: (\d+)");
                Assert.Equal(ids[1].Groups[1].Value, ids[2].Groups[1].Value);
                Assert.True(long.Parse(ids[0].Groups[1].Value) < long.Parse(ids[1].Groups[1].Value));
                Assert.True(long.Parse(ids[1].Groups[1].Value) < long.Parse(ids[3].Groups[1].Value));
            }
            finally { Object.DestroyImmediate(graph); }
        }

        [Fact]
        public void ReadManagedReferencesKeepTheirIdsWhenWrittenAgain()
        {
            var graph = Graph();
            var copy = ScriptableObject.CreateInstance<SavedGraph>();
            try
            {
                var text = UnityYamlWriter.Write(new Object[] { graph });
                new YamlReader(null).ReadScriptObject(copy, UnityYamlText.Parse(text)[0].Body.ToNode());
                Assert.Same(copy.shapes[0], copy.shapes[1]);
                Assert.Same(((SavedBox)copy.main).inner, copy.shapes[0]);
                Assert.Null(copy.shapes[2]);
                Assert.Null(copy.empty);
                copy.name = graph.name;
                Assert.Equal(text, UnityYamlWriter.Write(new Object[] { copy }));
                // A node added since gets a new id, after the others.
                copy.shapes.Add(new SavedCircle { name = "new" });
                var again = UnityYamlWriter.Write(new Object[] { copy });
                var ids = Regex.Matches(again, @"- rid: (\d+)\n      type");
                Assert.Equal(4, ids.Count);
            }
            finally
            {
                Object.DestroyImmediate(graph);
                Object.DestroyImmediate(copy);
            }
        }

        [Fact]
        public void QuotedScalarsOverSeveralLinesAreOneValue()
        {
            const string text = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &1\nMonoBehaviour:\n  multiline: 'line one\n\n    line two: \"quoted\"'\n  texts:\n  - 'two\n\n\n    lines'\n  - 'trailing\n\n'\n  after: 1\n";
            var docs = UnityYamlText.Parse(text);
            var body = docs[0].Body;
            Assert.Equal(new[] { "multiline", "texts", "after" }, body.Keys);
            Assert.Equal("line one\nline two: \"quoted\"", body.Get("multiline").Text);
            Assert.Equal(2, body.Get("texts").Items.Count);
            Assert.Equal(text, UnityYamlText.Write(docs));
        }

        [Fact]
        public void AnOverlayKeepsWhatItDoesNotWrite()
        {
            var body = UnityYamlText.Parse("--- !u!108 &1\nLight:\n  m_Enabled: 1\n  m_Shadows:\n    m_Type: 2\n    m_Bias: 0.05\n  m_Cookie: {fileID: 7, guid: 0000000000000000e000000000000000, type: 0}\n  m_Unknown: 3\n")[0].Body;
            var written = UnityYamlText.Parse("--- !u!108 &1\nLight:\n  m_Shadows:\n    m_Type: 1\n  m_Cookie: " + UnityYamlWriter.Writer.UnlocatedReference + "\n  m_Added: 4\n")[0].Body;
            SceneFiles.Overlay(body, written);
            Assert.Equal(new[] { "m_Enabled", "m_Shadows", "m_Cookie", "m_Added", "m_Unknown" }, body.Keys);
            Assert.Equal("1", body.Get("m_Shadows").Get("m_Type").Raw);
            Assert.Equal("0.05", body.Get("m_Shadows").Get("m_Bias").Raw);
            // A reference Unbound cannot name keeps the file's.
            Assert.Equal("7", body.Get("m_Cookie").Get("fileID").Text);
            // With no file value to keep, it is written as none.
            var fresh = UnityYamlText.Parse("--- !u!108 &1\nLight:\n  m_Enabled: 1\n")[0].Body;
            int unlocated = 0;
            SceneFiles.Overlay(fresh, written, ref unlocated);
            Assert.Equal(1, unlocated);
            Assert.Equal("{fileID: 0}", UnityYamlText.FlowText(fresh.Get("m_Cookie")));
        }

        [Fact]
        public void RectTransformWriteSerializedMasksDrivenPropertiesAndZeroesLocalPositionXY()
        {
            var go = new GameObject("Canvas", typeof(RectTransform), typeof(Canvas));
            try
            {
                var rt = (RectTransform)go.transform;
                var canvas = go.GetComponent<Canvas>();
                rt.m_LocalRotation = Quaternion.Euler(0f, 0f, 30f);
                rt.m_LocalPosition = new Vector3(640f, 360f, 12f);
                rt.m_LocalScale = new Vector3(0.5f, 0.75f, 2f);
                rt.m_AnchorMin = new Vector2(0.1f, 0.2f);
                rt.m_AnchorMax = new Vector2(0.8f, 0.9f);
                rt.m_AnchoredPosition = new Vector2(42f, -15f);
                rt.m_SizeDelta = new Vector2(1920f, 1080f);
                rt.m_Pivot = new Vector2(0.5f, 0.5f);

                var ids = new Dictionary<Object, long> { [go] = 1, [rt] = 2, [canvas] = 3 };
                YText WriteRt() => SceneFiles.Body(w => rt.WriteSerialized(w), ids, default);

                // 1. Undriven RectTransform: m_LocalPosition zeroes X/Y while preserving Z and all RectTransform fields.
                var undriven = WriteRt();
                Assert.Equal("{x: 0, y: 0, z: 12}", UnityYamlText.FlowText(undriven.Get("m_LocalPosition")));
                Assert.Equal("{x: 0.5, y: 0.75, z: 2}", UnityYamlText.FlowText(undriven.Get("m_LocalScale")));
                Assert.Equal("{x: 42, y: -15}", UnityYamlText.FlowText(undriven.Get("m_AnchoredPosition")));
                Assert.Equal("{x: 1920, y: 1080}", UnityYamlText.FlowText(undriven.Get("m_SizeDelta")));
                Assert.Equal("{x: 0.5, y: 0.5}", UnityYamlText.FlowText(undriven.Get("m_Pivot")));

                // 2. DrivenTransformProperties.All (e.g. ScreenSpaceOverlay/Camera Canvas): all driven fields serialize as neutral defaults.
                rt.m_DrivenBy = canvas;
                rt.m_DrivenProperties = DrivenTransformProperties.All;
                var allDriven = WriteRt();
                Assert.Equal("{x: 0, y: 0, z: 0, w: 1}", UnityYamlText.FlowText(allDriven.Get("m_LocalRotation")));
                Assert.Equal("{x: 0, y: 0, z: 0}", UnityYamlText.FlowText(allDriven.Get("m_LocalPosition")));
                Assert.Equal("{x: 0, y: 0, z: 0}", UnityYamlText.FlowText(allDriven.Get("m_LocalScale")));
                Assert.Equal("{x: 0, y: 0}", UnityYamlText.FlowText(allDriven.Get("m_AnchorMin")));
                Assert.Equal("{x: 0, y: 0}", UnityYamlText.FlowText(allDriven.Get("m_AnchorMax")));
                Assert.Equal("{x: 0, y: 0}", UnityYamlText.FlowText(allDriven.Get("m_AnchoredPosition")));
                Assert.Equal("{x: 0, y: 0}", UnityYamlText.FlowText(allDriven.Get("m_SizeDelta")));
                Assert.Equal("{x: 0, y: 0}", UnityYamlText.FlowText(allDriven.Get("m_Pivot")));

                // 3. Partial driven mask: only driven axes serialize as zero; non-driven axes remain intact.
                rt.m_DrivenProperties = DrivenTransformProperties.ScaleX
                    | DrivenTransformProperties.AnchoredPositionY
                    | DrivenTransformProperties.SizeDeltaX
                    | DrivenTransformProperties.PivotY;
                var partial = WriteRt();
                Assert.Equal("{x: 0, y: 0, z: 12}", UnityYamlText.FlowText(partial.Get("m_LocalPosition")));
                Assert.Equal("{x: 0, y: 0.75, z: 2}", UnityYamlText.FlowText(partial.Get("m_LocalScale")));
                Assert.Equal("{x: 42, y: 0}", UnityYamlText.FlowText(partial.Get("m_AnchoredPosition")));
                Assert.Equal("{x: 0, y: 1080}", UnityYamlText.FlowText(partial.Get("m_SizeDelta")));
                Assert.Equal("{x: 0.5, y: 0}", UnityYamlText.FlowText(partial.Get("m_Pivot")));

                // 4. Control: once the driver is destroyed, live values serialize again.
                Object.DestroyImmediate(canvas);
                var released = WriteRt();
                Assert.Equal("{x: 0.5, y: 0.75, z: 2}", UnityYamlText.FlowText(released.Get("m_LocalScale")));
                Assert.Equal("{x: 1920, y: 1080}", UnityYamlText.FlowText(released.Get("m_SizeDelta")));
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Fact]
        public void OverlayPreservesOriginalFormattingForUnchangedWrappedValues()
        {
            const string original = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &1\nMonoBehaviour:\n"
                + "  m_Ref: {fileID: 11400000, guid: 51f58118c226b0841b6abd6de6607e4f,\n    type: 2}\n"
                + "  m_Text: 'first part\n    second part'\n"
                + "  m_Count: 3\n";
            var docs = UnityYamlText.Parse(original);
            var written = UnityYamlText.Parse("--- !u!114 &1\nMonoBehaviour:\n"
                + "  m_Ref: {fileID: 11400000, guid: 51f58118c226b0841b6abd6de6607e4f, type: 2}\n"
                + "  m_Text: 'first part second part'\n"
                + "  m_Count: 3\n")[0].Body;
            SceneFiles.Overlay(docs[0].Body, written);
            Assert.Equal(original, UnityYamlText.Write(docs));

            // Control: when a value genuinely changes, Overlay writes the updated value.
            var changed = UnityYamlText.Parse("--- !u!114 &1\nMonoBehaviour:\n"
                + "  m_Ref: {fileID: 11400000, guid: 51f58118c226b0841b6abd6de6607e4f, type: 3}\n"
                + "  m_Text: 'different'\n"
                + "  m_Count: 4\n")[0].Body;
            SceneFiles.Overlay(docs[0].Body, changed);
            var outText = UnityYamlText.Write(docs);
            Assert.Contains("type: 3}", outText);
            Assert.Contains("m_Text: 'different'", outText);
            Assert.Contains("m_Count: 4", outText);

            // Resolve (used by MonoBehaviour script writes) also preserves original wrapped flow-map and scalar formatting.
            var monoDocs = UnityYamlText.Parse(original);
            int unlocated = 0;
            monoDocs[0].Body = SceneFiles.Resolve(written.Clone(), monoDocs[0].Body, ref unlocated);
            Assert.Equal(0, unlocated);
            Assert.Equal(original, UnityYamlText.Write(monoDocs));
        }

        sealed class MissingRefProbeBehaviour : MonoBehaviour
        {
            public Texture2D m_sharedTexture;
            public int count;
        }

        sealed class NullRefResolver : Unbound.Runtime.IReferenceResolver
        {
            public Object Resolve(Unbound.Runtime.ObjectRef reference, Type expected) => null;
        }

        [Fact]
        public void MissingExternalAssetReference_PreservedOnSave_AndClearedWhenExplicitlyReset()
        {
            var go = new GameObject("MissingRefProbe");
            try
            {
                var mb = go.AddComponent<MissingRefProbeBehaviour>();
                var doc = UnityYamlText.Parse(
                    "--- !u!114 &1\nMonoBehaviour:\n"
                    + "  m_sharedTexture: {fileID: 3224846986475014535, guid: 621cc909c27ff454b808dd5e48b74663, type: 2}\n"
                    + "  count: 5\n")[0];
                var reader = new Unbound.Runtime.YamlReader(new NullRefResolver());
                reader.ReadScriptObject(mb, doc.Body.ToNode());
                Assert.True(mb.m_sharedTexture == null);
                Assert.Equal(5, mb.count);

                var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [go] = 1, [mb] = 2 };

                // 1) Unmodified field preserves its missing external GUID/fileID reference on write.
                var preserved = SceneFiles.Body(w => w.ScriptBody(mb), ids, null);
                Assert.Equal(
                    "{fileID: 3224846986475014535, guid: 621cc909c27ff454b808dd5e48b74663, type: 2}",
                    UnityYamlText.FlowText(preserved.Get("m_sharedTexture")));

                // 2) Control: explicitly clearing via SerializedProperty + ApplyModifiedProperties writes {fileID: 0}.
                var so = new UnityEditor.SerializedObject(mb);
                var prop = so.FindProperty("m_sharedTexture");
                Assert.NotNull(prop);
                prop.objectReferenceValue = null;
                Assert.True(so.ApplyModifiedPropertiesWithoutUndo());
                var cleared = SceneFiles.Body(w => w.ScriptBody(mb), ids, null);
                Assert.Equal("{fileID: 0}", UnityYamlText.FlowText(cleared.Get("m_sharedTexture")));

                // 3) Control: assigning a live object replaces a recorded missing reference.
                reader.ReadScriptObject(mb, doc.Body.ToNode());
                var liveTex = new Texture2D(1, 1);
                try
                {
                    ids[liveTex] = 99;
                    mb.m_sharedTexture = liveTex;
                    var assigned = SceneFiles.Body(w => w.ScriptBody(mb), ids, null);
                    Assert.Equal("{fileID: 99}", UnityYamlText.FlowText(assigned.Get("m_sharedTexture")));
                }
                finally { Object.DestroyImmediate(liveTex); }
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Serializable]
        sealed class NestedMissingFontHolder
        {
            public Font m_Font;
            public int m_FontSize;
        }

        [Serializable]
        struct NestedMissingStructHolder
        {
            public Texture2D m_Icon;
        }

        [Serializable]
        sealed class ManagedRefMissingIconPayload
        {
            public Texture2D m_Icon;
        }

        sealed class NestedMissingRefProbeBehaviour : MonoBehaviour
        {
            public Texture2D m_Icon;
            public NestedMissingFontHolder m_FontData = new NestedMissingFontHolder();
            public NestedMissingStructHolder m_StructData;
            public List<Texture2D> m_Textures = new List<Texture2D>();
            [SerializeReference] public ManagedRefMissingIconPayload m_ManagedPayload;
        }

        [Fact]
        public void MissingExternalAssetReference_NestedClassStructAndList_PreservedAndCleared()
        {
            var go = new GameObject("NestedMissingRefProbe");
            try
            {
                var mb = go.AddComponent<NestedMissingRefProbeBehaviour>();
                var doc = UnityYamlText.Parse(
                    "--- !u!114 &1\nMonoBehaviour:\n"
                    + "  m_Icon: {fileID: 0}\n"
                    + "  m_FontData:\n"
                    + "    m_Font: {fileID: 12800000, guid: 2761556540dbc3140ac251b9fd74d14b, type: 3}\n"
                    + "    m_FontSize: 80\n"
                    + "  m_StructData:\n"
                    + "    m_Icon: {fileID: 2800000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\n"
                    + "  m_Textures:\n"
                    + "  - {fileID: 2800000, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 3}\n"
                    + "  m_ManagedPayload:\n"
                    + "    rid: 100\n"
                    + "  references:\n"
                    + "    version: 2\n"
                    + "    RefIds:\n"
                    + "    - rid: 100\n"
                    + "      type: {class: SceneSaveWriterTests/ManagedRefMissingIconPayload, ns: UnityEngine.Tests, asm: UnityEngine.Tests}\n"
                    + "      data:\n"
                    + "        m_Icon: {fileID: 2800000, guid: cccccccccccccccccccccccccccccccc, type: 3}\n")[0];
                var reader = new Unbound.Runtime.YamlReader(new NullRefResolver());
                reader.ReadScriptObject(mb, doc.Body.ToNode());
                Assert.True(mb.m_Icon == null);
                Assert.True(mb.m_FontData.m_Font == null);
                Assert.Equal(80, mb.m_FontData.m_FontSize);
                Assert.True(mb.m_StructData.m_Icon == null);
                Assert.Single(mb.m_Textures);
                Assert.True(mb.m_Textures[0] == null);
                Assert.NotNull(mb.m_ManagedPayload);

                var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [go] = 1, [mb] = 2 };

                // Unmodified nested class, struct, and list elements preserve their unresolved GUIDs,
                // while an unresolved ref inside [SerializeReference] does not alias the root m_Icon field.
                var preserved = SceneFiles.Body(w => w.ScriptBody(mb), ids, null);
                Assert.Equal("{fileID: 0}", UnityYamlText.FlowText(preserved.Get("m_Icon")));
                Assert.Equal(
                    "{fileID: 12800000, guid: 2761556540dbc3140ac251b9fd74d14b, type: 3}",
                    UnityYamlText.FlowText(preserved.Get("m_FontData").Get("m_Font")));
                Assert.Equal(
                    "{fileID: 2800000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}",
                    UnityYamlText.FlowText(preserved.Get("m_StructData").Get("m_Icon")));
                Assert.Equal(
                    "{fileID: 2800000, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 3}",
                    UnityYamlText.FlowText(preserved.Get("m_Textures").Items[0]));

                // Control 1: explicitly clearing via SerializedProperty clears only the nested path.
                var so = new UnityEditor.SerializedObject(mb);
                var fontProp = so.FindProperty("m_FontData.m_Font");
                Assert.NotNull(fontProp);
                fontProp.objectReferenceValue = null;
                Assert.True(so.ApplyModifiedPropertiesWithoutUndo());
                var cleared = SceneFiles.Body(w => w.ScriptBody(mb), ids, null);
                Assert.Equal("{fileID: 0}", UnityYamlText.FlowText(cleared.Get("m_FontData").Get("m_Font")));
                Assert.Equal(
                    "{fileID: 2800000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}",
                    UnityYamlText.FlowText(cleared.Get("m_StructData").Get("m_Icon")));

                // Control 2: assigning a live object replaces the missing reference in a list element.
                var liveTex = new Texture2D(1, 1);
                try
                {
                    ids[liveTex] = 77;
                    mb.m_Textures[0] = liveTex;
                    var assigned = SceneFiles.Body(w => w.ScriptBody(mb), ids, null);
                    Assert.Equal("{fileID: 77}", UnityYamlText.FlowText(assigned.Get("m_Textures").Items[0]));
                }
                finally { Object.DestroyImmediate(liveTex); }
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Fact]
        public void SceneSave_PreservesRemovedComponentsOfRemovedPrefabGameObject_AndMissingPrefabDocuments()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-scenesave-prefab-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempDir, "Assets"));
            string prevProject = ProjectInfo.ProjectPath;
            string prevUnbound = ProjectInfo.UnboundDirectoryPath;
            string prefabGuid = "b522822e5751e414f9c1cba405de157c";
            string missingGuid = "e3aaf018941d178489c2b42da01b72e7";
            string sceneRel = "Assets/TestRoundTrip.unity";
            string scenePath = System.IO.Path.Combine(tempDir, sceneRel);

            var sourceRoot = new GameObject("RootPrefab");
            var sourceChild = new GameObject("RemovedChild");
            sourceChild.transform.SetParent(sourceRoot.transform, false);
            var sourceMeshFilter = sourceChild.AddComponent<MeshFilter>();
            var sourceMeshRenderer = sourceChild.AddComponent<MeshRenderer>();
            var scene = SceneRegistry.Create("TestRoundTrip", sceneRel, -1);
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = System.IO.Path.Combine(tempDir, "Library", "Unbound");
                System.IO.Directory.CreateDirectory(ProjectInfo.UnboundDirectoryPath);

                // Register the source prefab in AssetDatabaseRuntime so AssetDatabaseRuntime.Load resolves its components.
                var loadedPrefab = new Unbound.Runtime.LoadedFile
                {
                    Guid = prefabGuid,
                    Path = "Assets/RootPrefab.prefab",
                    MainFileId = 1000,
                    MainObject = sourceRoot,
                };
                loadedPrefab.Objects[1000] = sourceRoot;
                loadedPrefab.Objects[1001] = sourceRoot.transform;
                loadedPrefab.Objects[2000] = sourceChild;
                loadedPrefab.Objects[2001] = sourceChild.transform;
                loadedPrefab.Objects[2002] = sourceMeshFilter;
                loadedPrefab.Objects[2003] = sourceMeshRenderer;
                AssetDatabaseRuntime.AddLoaded(loadedPrefab);

                string originalYaml =
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"
                    + "--- !u!1 &262575652\n"
                    + "GameObject:\n"
                    + "  m_ObjectHideFlags: 0\n"
                    + "  m_CorrespondingSourceObject: {fileID: -927199367670048503, guid: " + missingGuid + ", type: 3}\n"
                    + "  m_PrefabInstance: {fileID: 2045954001}\n"
                    + "  m_PrefabAsset: {fileID: 0}\n"
                    + "  serializedVersion: 6\n"
                    + "  m_Component:\n"
                    + "  - component: {fileID: 262575655}\n"
                    + "  m_Layer: 0\n"
                    + "  m_Name: MissingCube\n"
                    + "  m_TagString: Untagged\n"
                    + "  m_IsActive: 1\n"
                    + "--- !u!4 &262575655\n"
                    + "Transform:\n"
                    + "  m_ObjectHideFlags: 0\n"
                    + "  m_CorrespondingSourceObject: {fileID: -4216859302048453862, guid: " + missingGuid + ", type: 3}\n"
                    + "  m_PrefabInstance: {fileID: 2045954001}\n"
                    + "  m_PrefabAsset: {fileID: 0}\n"
                    + "  m_GameObject: {fileID: 262575652}\n"
                    + "  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}\n"
                    + "  m_LocalPosition: {x: 0, y: 0, z: 0}\n"
                    + "  m_LocalScale: {x: 1, y: 1, z: 1}\n"
                    + "  m_Children: []\n"
                    + "  m_Father: {fileID: 0}\n"
                    + "--- !u!1001 &1465979062\n"
                    + "PrefabInstance:\n"
                    + "  m_ObjectHideFlags: 0\n"
                    + "  serializedVersion: 2\n"
                    + "  m_Modification:\n"
                    + "    serializedVersion: 3\n"
                    + "    m_TransformParent: {fileID: 0}\n"
                    + "    m_Modifications: []\n"
                    + "    m_RemovedComponents:\n"
                    + "    - {fileID: 2002, guid: " + prefabGuid + ", type: 3}\n"
                    + "    - {fileID: 2003, guid: " + prefabGuid + ", type: 3}\n"
                    + "    m_RemovedGameObjects:\n"
                    + "    - {fileID: 2000, guid: " + prefabGuid + ", type: 3}\n"
                    + "    m_AddedGameObjects: []\n"
                    + "    m_AddedComponents: []\n"
                    + "  m_SourcePrefab: {fileID: 100100000, guid: " + prefabGuid + ", type: 3}\n"
                    + "--- !u!1001 &2045954001\n"
                    + "PrefabInstance:\n"
                    + "  m_ObjectHideFlags: 0\n"
                    + "  serializedVersion: 2\n"
                    + "  m_Modification:\n"
                    + "    serializedVersion: 3\n"
                    + "    m_TransformParent: {fileID: 0}\n"
                    + "    m_Modifications: []\n"
                    + "    m_RemovedComponents: []\n"
                    + "    m_RemovedGameObjects: []\n"
                    + "    m_AddedGameObjects: []\n"
                    + "    m_AddedComponents: []\n"
                    + "  m_SourcePrefab: {fileID: 100100000, guid: " + missingGuid + ", type: 3}\n";
                System.IO.File.WriteAllText(scenePath, originalYaml);

                // Build live scene root for PrefabInstance 1465979062 (child 2000 removed, so only root 1000 is live).
                var instData = new Unbound.Runtime.PrefabInstanceData
                {
                    FileId = 1465979062,
                    SourceGuid = prefabGuid,
                    Edited = true,
                };
                var liveRoot = new GameObject("RootPrefab");
                scene.IsLoaded = true;
                SceneRegistry.Loaded.Add(scene);
                SceneRegistry.MoveToScene(liveRoot, scene);
                Unbound.Runtime.PrefabLinks.Set(liveRoot, new Unbound.Runtime.PrefabLink { Instance = instData, SourceFileId = 1000, SourceGuid = prefabGuid });
                Unbound.Runtime.PrefabLinks.Set(liveRoot.transform, new Unbound.Runtime.PrefabLink { Instance = instData, SourceFileId = 1001, SourceGuid = prefabGuid });
                scene.FileIds[liveRoot] = 10000;
                scene.FileIds[liveRoot.transform] = 10001;

                string saved = SceneFiles.Write(scene);
                Assert.NotNull(saved);
                Assert.Contains("{fileID: 2002, guid: " + prefabGuid + ", type: 3}", saved);
                Assert.Contains("{fileID: 2003, guid: " + prefabGuid + ", type: 3}", saved);
                Assert.Contains("--- !u!1 &262575652", saved);
                Assert.Contains("--- !u!4 &262575655", saved);
                Assert.Contains("--- !u!1001 &2045954001", saved);

                // Control 1: if RemovedChild + component 2002 are restored on the instance, 2002 is dropped from m_RemovedComponents while 2003 stays.
                var restoredChild = new GameObject("RemovedChild");
                restoredChild.transform.SetParent(liveRoot.transform, false);
                var restoredMf = restoredChild.AddComponent<MeshFilter>();
                Unbound.Runtime.PrefabLinks.Set(restoredChild, new Unbound.Runtime.PrefabLink { Instance = instData, SourceFileId = 2000, SourceGuid = prefabGuid });
                Unbound.Runtime.PrefabLinks.Set(restoredChild.transform, new Unbound.Runtime.PrefabLink { Instance = instData, SourceFileId = 2001, SourceGuid = prefabGuid });
                Unbound.Runtime.PrefabLinks.Set(restoredMf, new Unbound.Runtime.PrefabLink { Instance = instData, SourceFileId = 2002, SourceGuid = prefabGuid });
                string savedAfterRestore = SceneFiles.Write(scene);
                Assert.NotNull(savedAfterRestore);
                Assert.DoesNotContain("{fileID: 2002, guid: " + prefabGuid + ", type: 3}", savedAfterRestore);
                Assert.Contains("{fileID: 2003, guid: " + prefabGuid + ", type: 3}", savedAfterRestore);
            }
            finally
            {
                AssetDatabaseRuntime.EvictForDomainReloadBatch(new HashSet<string> { prefabGuid });
                foreach (var root in scene.Roots.ToArray())
                    if (root != null) Object.DestroyImmediate(root);
                SceneRegistry.Loaded.Remove(scene);
                Object.DestroyImmediate(sourceRoot);
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ParticleSystemAndRendererPreserveInactiveCurvesRotationOrderBurstsAndVertexStreamsOnRoundTrip()
        {
            var go = new GameObject("ParticleRoundTrip");
            try
            {
                var ps = go.AddComponent<ParticleSystem>();
                var psr = go.GetComponent<ParticleSystemRenderer>();
                Assert.NotNull(psr);

                const string psYaml =
                    "lengthInSec: 3\n"
                    + "simulationSpeed: 2\n"
                    + "looping: 0\n"
                    + "playOnAwake: 1\n"
                    + "startDelay:\n"
                    + "  serializedVersion: 2\n"
                    + "  minMaxState: 0\n"
                    + "  scalar: 0\n"
                    + "  minScalar: 0\n"
                    + "  maxCurve:\n"
                    + "    serializedVersion: 2\n"
                    + "    m_Curve:\n"
                    + "    - serializedVersion: 3\n"
                    + "      time: 0\n"
                    + "      value: 1\n"
                    + "      inSlope: 0\n"
                    + "      outSlope: 0\n"
                    + "      tangentMode: 0\n"
                    + "      weightedMode: 0\n"
                    + "      inWeight: 0.33333334\n"
                    + "      outWeight: 0.33333334\n"
                    + "    m_PreInfinity: 2\n"
                    + "    m_PostInfinity: 2\n"
                    + "    m_RotationOrder: 4\n"
                    + "  minCurve:\n"
                    + "    serializedVersion: 2\n"
                    + "    m_Curve:\n"
                    + "    - serializedVersion: 3\n"
                    + "      time: 0\n"
                    + "      value: 0\n"
                    + "      inSlope: 0\n"
                    + "      outSlope: 0\n"
                    + "      tangentMode: 0\n"
                    + "      weightedMode: 0\n"
                    + "      inWeight: 0.33333334\n"
                    + "      outWeight: 0.33333334\n"
                    + "    m_PreInfinity: 2\n"
                    + "    m_PostInfinity: 2\n"
                    + "    m_RotationOrder: 0\n"
                    + "InitialModule:\n"
                    + "  startLifetime:\n"
                    + "    serializedVersion: 2\n"
                    + "    minMaxState: 3\n"
                    + "    scalar: 3\n"
                    + "    minScalar: 2\n"
                    + "    maxCurve:\n"
                    + "      serializedVersion: 2\n"
                    + "      m_Curve:\n"
                    + "      - serializedVersion: 3\n"
                    + "        time: 0\n"
                    + "        value: 1\n"
                    + "        inSlope: 0\n"
                    + "        outSlope: 0\n"
                    + "        tangentMode: 0\n"
                    + "        weightedMode: 0\n"
                    + "        inWeight: 0.33333334\n"
                    + "        outWeight: 0.33333334\n"
                    + "      m_PreInfinity: 2\n"
                    + "      m_PostInfinity: 2\n"
                    + "      m_RotationOrder: 0\n"
                    + "    minCurve:\n"
                    + "      serializedVersion: 2\n"
                    + "      m_Curve:\n"
                    + "      - serializedVersion: 3\n"
                    + "        time: 0\n"
                    + "        value: 0.5\n"
                    + "        inSlope: 0\n"
                    + "        outSlope: 0\n"
                    + "        tangentMode: 0\n"
                    + "        weightedMode: 0\n"
                    + "        inWeight: 0.33333334\n"
                    + "        outWeight: 0.33333334\n"
                    + "      m_PreInfinity: 2\n"
                    + "      m_PostInfinity: 2\n"
                    + "      m_RotationOrder: 0\n"
                    + "EmissionModule:\n"
                    + "  enabled: 1\n"
                    + "  rateOverTime:\n"
                    + "    serializedVersion: 2\n"
                    + "    minMaxState: 0\n"
                    + "    scalar: 0\n"
                    + "    minScalar: 10\n"
                    + "  m_Bursts:\n"
                    + "  - serializedVersion: 2\n"
                    + "    time: 0\n"
                    + "    countCurve:\n"
                    + "      serializedVersion: 2\n"
                    + "      minMaxState: 0\n"
                    + "      scalar: 33\n"
                    + "      minScalar: 33\n"
                    + "      maxCurve:\n"
                    + "        serializedVersion: 2\n"
                    + "        m_Curve:\n"
                    + "        - serializedVersion: 3\n"
                    + "          time: 0\n"
                    + "          value: 0.75\n"
                    + "          inSlope: 0\n"
                    + "          outSlope: 0\n"
                    + "          tangentMode: 0\n"
                    + "          weightedMode: 0\n"
                    + "          inWeight: 0.33333334\n"
                    + "          outWeight: 0.33333334\n"
                    + "        m_PreInfinity: 2\n"
                    + "        m_PostInfinity: 2\n"
                    + "        m_RotationOrder: 0\n"
                    + "      minCurve:\n"
                    + "        serializedVersion: 2\n"
                    + "        m_Curve:\n"
                    + "        - serializedVersion: 3\n"
                    + "          time: 0\n"
                    + "          value: 0.25\n"
                    + "          inSlope: 0\n"
                    + "          outSlope: 0\n"
                    + "          tangentMode: 0\n"
                    + "          weightedMode: 0\n"
                    + "          inWeight: 0.33333334\n"
                    + "          outWeight: 0.33333334\n"
                    + "        m_PreInfinity: 2\n"
                    + "        m_PostInfinity: 2\n"
                    + "        m_RotationOrder: 0\n"
                    + "    cycleCount: 1\n"
                    + "    repeatInterval: 0.01\n"
                    + "    probability: 1\n";
                const string psrYaml =
                    "m_UseCustomVertexStreams: 0\n"
                    + "m_VertexStreams: 0001030405\n"
                    + "m_UseCustomTrailVertexStreams: 0\n"
                    + "m_TrailVertexStreams: 0001030405\n";

                ps.ReadSerialized(ParseYamlNode(psYaml), null);
                psr.ReadSerialized(ParseYamlNode(psrYaml), null);

                // Runtime stream count stays on the default 4 streams when custom streams are disabled.
                Assert.Equal(4, psr.activeVertexStreamsCount);

                var psOut = new System.Text.StringBuilder();
                ps.WriteSerialized(new UnityYamlWriter.Writer(psOut, new Dictionary<Object, long>(ReferenceEqualityComparer.Instance)));
                string writtenPs = psOut.ToString();
                Assert.Contains("value: 0.5", writtenPs);
                Assert.Contains("value: 0.75", writtenPs);
                Assert.Contains("value: 0.25", writtenPs);
                Assert.Contains("m_RotationOrder: 0", writtenPs);
                Assert.Contains("minScalar: 10", writtenPs);

                var psrOut = new System.Text.StringBuilder();
                psr.WriteSerialized(new UnityYamlWriter.Writer(psrOut, new Dictionary<Object, long>(ReferenceEqualityComparer.Instance)));
                string writtenPsr = psrOut.ToString();
                Assert.Contains("m_UseCustomVertexStreams: 0", writtenPsr);
                Assert.Contains("m_VertexStreams: 0001030405", writtenPsr);
                Assert.Contains("m_TrailVertexStreams: 0001030405", writtenPsr);

                // Control: programmatic edits replace preserved YAML payloads.
                var main = ps.main;
                main.startLifetime = new ParticleSystem.MinMaxCurve(4f);
                ps.emission.SetBursts(new[] { new ParticleSystem.Burst(0.5f, (short)12) });
                psr.SetActiveVertexStreams(new List<ParticleSystemVertexStream> { ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Color });

                var psMutatedOut = new System.Text.StringBuilder();
                ps.WriteSerialized(new UnityYamlWriter.Writer(psMutatedOut, new Dictionary<Object, long>(ReferenceEqualityComparer.Instance)));
                string mutatedPs = psMutatedOut.ToString();
                Assert.DoesNotContain("value: 0.5", mutatedPs);
                Assert.DoesNotContain("value: 0.75", mutatedPs);
                Assert.Contains("scalar: 12", mutatedPs);

                var psrMutatedOut = new System.Text.StringBuilder();
                psr.WriteSerialized(new UnityYamlWriter.Writer(psrMutatedOut, new Dictionary<Object, long>(ReferenceEqualityComparer.Instance)));
                string mutatedPsr = psrMutatedOut.ToString();
                Assert.Contains("m_UseCustomVertexStreams: 1", mutatedPsr);
                Assert.Contains("m_VertexStreams: 0003", mutatedPsr);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        sealed class ScriptableListHolder : ScriptableObject
        {
            [SerializeField] public List<ScriptableObject> items = new List<ScriptableObject>();
        }

        [Fact]
        public void YamlWriterPreservesMissingScriptAssetPlaceholderReferenceAndZeroesDestroyedRuntimeObject()
        {
            const string missingAssetGuid = "ddbca68e9ba38984caef19f2e6ff9b5d";
            var placeholder = ScriptableObject.CreateInstanceWithoutCallbacks(typeof(ScriptableObject));
            placeholder.m_MissingScriptPlaceholder = true;
            placeholder.m_Destroyed = true;
            placeholder.IsPersistentAsset = true;

            var destroyedRuntime = ScriptableObject.CreateInstance<ScriptableListHolder>();
            Object.DestroyImmediate(destroyedRuntime);

            var holder = ScriptableObject.CreateInstance<ScriptableListHolder>();
            var registeredFile = new LoadedFile { Guid = missingAssetGuid, Path = "Assets/MissingBuilder.asset", MainObject = placeholder };
            registeredFile.Objects[11400000] = placeholder;
            AssetDatabaseRuntime.AddLoaded(registeredFile);
            try
            {
                holder.items.Add(placeholder);
                holder.items.Add(destroyedRuntime);

                var sb = new System.Text.StringBuilder();
                var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [holder] = 11400000 };
                var writer = new UnityYamlWriter.Writer(sb, ids, null, null, new AssetDatabaseRuntime.Locations());
                writer.ScriptBody(holder);
                string yaml = sb.ToString();

                Assert.Contains($"- {{fileID: 11400000, guid: {missingAssetGuid}, type: 2}}", yaml);
                Assert.Contains("- {fileID: 0}", yaml);

                // Round-trip deserialize: the missing-script placeholder comes back as a non-C#-null
                // ScriptableObject (so GetType() does not throw NullReferenceException) while comparing == null.
                var reloaded = ScriptableObject.CreateInstance<ScriptableListHolder>();
                try
                {
                    new YamlReader(new LoadedFile { Guid = "0123456789abcdef0123456789abcdef" }).ReadScriptObject(
                        reloaded,
                        UnityYamlText.Parse("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &1\nMonoBehaviour:\n" + yaml)[0].Body.ToNode());
                    Assert.Equal(2, reloaded.items.Count);
                    Assert.NotNull((object)reloaded.items[0]);
                    Assert.True(reloaded.items[0] == null);
                    Assert.Equal(typeof(ScriptableObject), reloaded.items[0].GetType());
                    Assert.Null((object)reloaded.items[1]);
                }
                finally
                {
                    Object.DestroyImmediate(reloaded);
                }
            }
            finally
            {
                AssetDatabaseRuntime.EvictForDomainReloadBatch(new HashSet<string> { missingAssetGuid });
                Object.DestroyImmediate(holder);
            }
        }

        [Fact]
        public void BuiltinRendererAndAnimatorPreserveUnresolvedExternalReferencesOnRoundTrip()
        {
            const string missingMatGuid = "3dff377f9e6d4404db5fa286c4beaa54";
            const string missingAvatarGuid = "e3d911aa2a3914aa8be2ac1e9d33c474";
            const string missingCtrlGuid = "817c7866b744148e08c610ce17701d7a";
            const string missingMeshGuid = "3735c732ab2bd476a910258ed53b00e2";

            var go = new GameObject("BuiltinMissingRefs");
            try
            {
                var mr = go.AddComponent<MeshRenderer>();
                var mf = go.AddComponent<MeshFilter>();
                var smr = go.AddComponent<SkinnedMeshRenderer>();
                var mc = go.AddComponent<MeshCollider>();
                var animator = go.AddComponent<Animator>();

                var mrYaml =
                    "m_Enabled: 1\n" +
                    "m_Materials:\n" +
                    $"- {{fileID: 21267103322679476, guid: {missingMatGuid}, type: 2}}\n" +
                    "- {fileID: 0}\n";
                var meshYaml = $"m_Mesh: {{fileID: 4300000, guid: {missingMeshGuid}, type: 3}}\n";
                var animYaml =
                    "m_Enabled: 1\n" +
                    $"m_Avatar: {{fileID: 9000000, guid: {missingAvatarGuid}, type: 3}}\n" +
                    $"m_Controller: {{fileID: 9100000, guid: {missingCtrlGuid}, type: 2}}\n";

                var resolver = new UnresolvedReferenceResolver();
                mr.ReadSerialized(ParseYamlNode(mrYaml), resolver);
                mf.ReadSerialized(ParseYamlNode(meshYaml), resolver);
                smr.ReadSerialized(ParseYamlNode(mrYaml + meshYaml), resolver);
                mc.ReadSerialized(ParseYamlNode("m_Enabled: 1\n" + meshYaml), resolver);
                animator.ReadSerialized(ParseYamlNode(animYaml), resolver);

                Assert.Equal(2, mr.m_Materials.Length);
                Assert.Null(mr.m_Materials[0]);
                Assert.Null(mf.sharedMesh);
                Assert.Null(smr.sharedMesh);
                Assert.Null(mc.sharedMesh);
                Assert.Null(animator.avatar);
                Assert.Null(animator.runtimeAnimatorController);

                var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
                var mrOut = new System.Text.StringBuilder();
                mr.WriteSerialized(new UnityYamlWriter.Writer(mrOut, ids));
                string mrWritten = mrOut.ToString();
                Assert.Contains($"- {{fileID: 21267103322679476, guid: {missingMatGuid}, type: 2}}", mrWritten);
                Assert.Contains("- {fileID: 0}", mrWritten);

                var mfOut = new System.Text.StringBuilder();
                mf.WriteSerialized(new UnityYamlWriter.Writer(mfOut, ids));
                Assert.Contains($"m_Mesh: {{fileID: 4300000, guid: {missingMeshGuid}, type: 3}}", mfOut.ToString());

                var smrOut = new System.Text.StringBuilder();
                smr.WriteSerialized(new UnityYamlWriter.Writer(smrOut, ids));
                Assert.Contains($"m_Mesh: {{fileID: 4300000, guid: {missingMeshGuid}, type: 3}}", smrOut.ToString());
                Assert.Contains($"- {{fileID: 21267103322679476, guid: {missingMatGuid}, type: 2}}", smrOut.ToString());

                var mcOut = new System.Text.StringBuilder();
                mc.WriteSerialized(new UnityYamlWriter.Writer(mcOut, ids));
                Assert.Contains($"m_Mesh: {{fileID: 4300000, guid: {missingMeshGuid}, type: 3}}", mcOut.ToString());

                var animOut = new System.Text.StringBuilder();
                animator.WriteSerialized(new UnityYamlWriter.Writer(animOut, ids));
                string animWritten = animOut.ToString();
                Assert.Contains($"m_Avatar: {{fileID: 9000000, guid: {missingAvatarGuid}, type: 3}}", animWritten);
                Assert.Contains($"m_Controller: {{fileID: 9100000, guid: {missingCtrlGuid}, type: 2}}", animWritten);

                // Control: refused assignment of an empty AnimatorOverrideController keeps m_Controller's missing ref.
                var emptyOverride = new AnimatorOverrideController();
                try
                {
                    animator.runtimeAnimatorController = emptyOverride;
                    var animAfterRefused = new System.Text.StringBuilder();
                    animator.WriteSerialized(new UnityYamlWriter.Writer(animAfterRefused, ids));
                    Assert.Contains($"m_Controller: {{fileID: 9100000, guid: {missingCtrlGuid}, type: 2}}", animAfterRefused.ToString());
                }
                finally
                {
                    Object.DestroyImmediate(emptyOverride);
                }

                // Control: CopyFrom onto an existing component clears stale missing refs when the source has none.
                var cleanGo = new GameObject("CleanSource");
                var targetGo = new GameObject("TargetComponent");
                try
                {
                    var cleanMf = cleanGo.AddComponent<MeshFilter>();
                    var targetMf = targetGo.AddComponent<MeshFilter>();
                    targetMf.CopyFrom(mf, o => o);
                    var copiedOut = new System.Text.StringBuilder();
                    targetMf.WriteSerialized(new UnityYamlWriter.Writer(copiedOut, ids));
                    Assert.Contains($"m_Mesh: {{fileID: 4300000, guid: {missingMeshGuid}, type: 3}}", copiedOut.ToString());

                    targetMf.CopyFrom(cleanMf, o => o);
                    var clearedOut = new System.Text.StringBuilder();
                    targetMf.WriteSerialized(new UnityYamlWriter.Writer(clearedOut, ids));
                    Assert.DoesNotContain(missingMeshGuid, clearedOut.ToString());
                    Assert.Contains("m_Mesh: {fileID: 0}", clearedOut.ToString());
                }
                finally
                {
                    Object.DestroyImmediate(targetGo);
                    Object.DestroyImmediate(cleanGo);
                }

                // Controls: explicit programmatic mutation clears the preserved unresolved references.
                mr.sharedMaterials = new Material[] { null };
                mf.sharedMesh = null;
                smr.sharedMesh = null;
                mc.sharedMesh = null;
                animator.avatar = null;
                animator.runtimeAnimatorController = null;

                var mrMutated = new System.Text.StringBuilder();
                mr.WriteSerialized(new UnityYamlWriter.Writer(mrMutated, ids));
                Assert.DoesNotContain(missingMatGuid, mrMutated.ToString());
                Assert.Contains("- {fileID: 0}", mrMutated.ToString());

                var mfMutated = new System.Text.StringBuilder();
                mf.WriteSerialized(new UnityYamlWriter.Writer(mfMutated, ids));
                Assert.DoesNotContain(missingMeshGuid, mfMutated.ToString());
                Assert.Contains("m_Mesh: {fileID: 0}", mfMutated.ToString());

                var smrMutated = new System.Text.StringBuilder();
                smr.WriteSerialized(new UnityYamlWriter.Writer(smrMutated, ids));
                Assert.DoesNotContain(missingMeshGuid, smrMutated.ToString());
                Assert.Contains("m_Mesh: {fileID: 0}", smrMutated.ToString());

                var mcMutated = new System.Text.StringBuilder();
                mc.WriteSerialized(new UnityYamlWriter.Writer(mcMutated, ids));
                Assert.DoesNotContain(missingMeshGuid, mcMutated.ToString());
                Assert.Contains("m_Mesh: {fileID: 0}", mcMutated.ToString());

                var animMutated = new System.Text.StringBuilder();
                animator.WriteSerialized(new UnityYamlWriter.Writer(animMutated, ids));
                Assert.DoesNotContain(missingAvatarGuid, animMutated.ToString());
                Assert.DoesNotContain(missingCtrlGuid, animMutated.ToString());
                Assert.Contains("m_Avatar: {fileID: 0}", animMutated.ToString());
                Assert.Contains("m_Controller: {fileID: 0}", animMutated.ToString());
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void GradientYamlAndJsonRoundTripPreserveUnusedTailSlotsAcrossLoadCloneAndKeyMutation()
        {
            // Measured on Unity 6000.0.71f1 Editor: Gradient stores fixed 8-slot backing arrays;
            // YAML/JSON read and write transfer all 8 slots, and SetKeys/colorKeys/alphaKeys
            // overwrite only [0..count) while leaving unused tail slots untouched.
            const string TailGradientYaml =
                "gradient:\n" +
                "  serializedVersion: 2\n" +
                "  key0: {r: 1, g: 0.5, b: 0.25, a: 1}\n" +
                "  key1: {r: 0.2, g: 0.4, b: 0.6, a: 0.5}\n" +
                "  key2: {r: 0.7882353, g: 0.24313726, b: 0, a: 0.3}\n" +
                "  key3: {r: 1, g: 0.85490197, b: 0.3764706, a: 0}\n" +
                "  key4: {r: 0, g: 0, b: 0, a: 0}\n" +
                "  key5: {r: 0, g: 0, b: 0, a: 0}\n" +
                "  key6: {r: 0, g: 0, b: 0, a: 0}\n" +
                "  key7: {r: 0, g: 0, b: 0, a: 0}\n" +
                "  ctime0: 0\n" +
                "  ctime1: 65535\n" +
                "  ctime2: 49151\n" +
                "  ctime3: 55898\n" +
                "  ctime4: 0\n" +
                "  ctime5: 0\n" +
                "  ctime6: 0\n" +
                "  ctime7: 0\n" +
                "  atime0: 0\n" +
                "  atime1: 32768\n" +
                "  atime2: 65535\n" +
                "  atime3: 0\n" +
                "  atime4: 0\n" +
                "  atime5: 0\n" +
                "  atime6: 0\n" +
                "  atime7: 0\n" +
                "  m_Mode: 0\n" +
                "  m_ColorSpace: -1\n" +
                "  m_NumColorKeys: 2\n" +
                "  m_NumAlphaKeys: 2\n";

            var holder = ScriptableObject.CreateInstance<SavedKinds>();
            try
            {
                var node = ParseYamlNode(TailGradientYaml);
                holder.gradient = BuiltinReaders.Gradient(node.Get("gradient"));

                // 1. Untouched YAML round-trip preserves all 8 slots verbatim.
                var untouchedYaml = Fields(UnityYamlWriter.Write(new Object[] { holder }));
                Assert.Contains("    key2: {r: 0.7882353, g: 0.24313726, b: 0, a: 0.3}\n", untouchedYaml);
                Assert.Contains("    key3: {r: 1, g: 0.85490197, b: 0.3764706, a: 0}\n", untouchedYaml);
                Assert.Contains("    ctime2: 49151\n", untouchedYaml);
                Assert.Contains("    ctime3: 55898\n", untouchedYaml);
                Assert.Contains("    atime2: 65535\n", untouchedYaml);

                // Equals ignores unused tail slots when active keys match.
                var activeOnly = new Gradient();
                activeOnly.SetKeys(holder.gradient.colorKeys, holder.gradient.alphaKeys);
                Assert.True(holder.gradient.Equals(activeOnly));

                // Clone / ParticleCopies / Object.Instantiate preserve tail slots and colorSpace too.
                var cloned = ParticleCopies.Gradient(holder.gradient);
                Assert.Equal(holder.gradient.RawKeyAt(2), cloned.RawKeyAt(2));
                Assert.Equal(49151, cloned.RawColorTimeAt(2));
                Assert.Equal(55898, cloned.RawColorTimeAt(3));
                Assert.Equal(65535, cloned.RawAlphaTimeAt(2));

                holder.gradient.colorSpace = ColorSpace.Linear;
                var instantiated = Object.Instantiate(holder);
                try
                {
                    Assert.Equal(ColorSpace.Linear, instantiated.gradient.colorSpace);
                    Assert.Equal(holder.gradient.RawKeyAt(2), instantiated.gradient.RawKeyAt(2));
                    Assert.Equal(holder.gradient.RawKeyAt(3), instantiated.gradient.RawKeyAt(3));
                    Assert.Equal(49151, instantiated.gradient.RawColorTimeAt(2));
                    Assert.Equal(55898, instantiated.gradient.RawColorTimeAt(3));
                    Assert.Equal(65535, instantiated.gradient.RawAlphaTimeAt(2));
                }
                finally { Object.DestroyImmediate(instantiated); }
                holder.gradient.colorSpace = ColorSpace.Uninitialized;

                // LineRenderer clone and startColor mutation preserve unused tail slots.
                var lineGo = new GameObject("LineGradHost");
                GameObject clonedLineGo = null;
                try
                {
                    var lr = lineGo.AddComponent<LineRenderer>();
                    lr.colorGradient = holder.gradient.Clone();
                    clonedLineGo = Object.Instantiate(lineGo);
                    var clonedLr = clonedLineGo.GetComponent<LineRenderer>();
                    Assert.Equal(holder.gradient.RawKeyAt(2), clonedLr.colorGradient.RawKeyAt(2));
                    Assert.Equal(49151, clonedLr.colorGradient.RawColorTimeAt(2));
                    Assert.Equal(65535, clonedLr.colorGradient.RawAlphaTimeAt(2));

                    clonedLr.startColor = Color.green;
                    Assert.Equal(holder.gradient.RawKeyAt(2), clonedLr.colorGradient.RawKeyAt(2));
                    Assert.Equal(49151, clonedLr.colorGradient.RawColorTimeAt(2));
                    Assert.Equal(65535, clonedLr.colorGradient.RawAlphaTimeAt(2));
                }
                finally
                {
                    if (clonedLineGo != null) Object.DestroyImmediate(clonedLineGo);
                    Object.DestroyImmediate(lineGo);
                }

                // Gradient.CopyFrom (used by VFXExpressionValues.GetGradient) preserves tail slots and colorSpace.
                var vfxCopy = new Gradient();
                holder.gradient.colorSpace = ColorSpace.Linear;
                vfxCopy.CopyFrom(holder.gradient);
                Assert.Equal(ColorSpace.Linear, vfxCopy.colorSpace);
                Assert.Equal(holder.gradient.RawKeyAt(2), vfxCopy.RawKeyAt(2));
                Assert.Equal(holder.gradient.RawKeyAt(3), vfxCopy.RawKeyAt(3));
                Assert.Equal(49151, vfxCopy.RawColorTimeAt(2));
                Assert.Equal(55898, vfxCopy.RawColorTimeAt(3));
                Assert.Equal(65535, vfxCopy.RawAlphaTimeAt(2));
                holder.gradient.colorSpace = ColorSpace.Uninitialized;

                // JSON round-trip preserves tail slots verbatim.
                string json = JsonUtility.ToJson(holder);
                Assert.Contains("\"ctime2\":49151", json);
                Assert.Contains("\"ctime3\":55898", json);
                Assert.Contains("\"atime2\":65535", json);
                var jsonHolder = ScriptableObject.CreateInstance<SavedKinds>();
                try
                {
                    JsonUtility.FromJsonOverwrite(json, jsonHolder);
                    Assert.Equal(json, JsonUtility.ToJson(jsonHolder));
                }
                finally { Object.DestroyImmediate(jsonHolder); }

                // 2. Mutation control: SetKeys with 2 new keys overwrites [0..1] and preserves [2..7].
                holder.gradient.SetKeys(
                    new[] { new GradientColorKey(new Color(0.1f, 0.2f, 0.3f, 1f), 0f), new GradientColorKey(new Color(0.9f, 0.8f, 0.7f, 1f), 1f) },
                    new[] { new GradientAlphaKey(0.8f, 0f), new GradientAlphaKey(0.2f, 1f) });
                var mutatedYaml = Fields(UnityYamlWriter.Write(new Object[] { holder }));
                Assert.Contains("    key0: {r: 0.1, g: 0.2, b: 0.3, a: 0.8}\n", mutatedYaml);
                Assert.Contains("    key1: {r: 0.9, g: 0.8, b: 0.7, a: 0.2}\n", mutatedYaml);
                Assert.Contains("    key2: {r: 0.7882353, g: 0.24313726, b: 0, a: 0.3}\n", mutatedYaml);
                Assert.Contains("    key3: {r: 1, g: 0.85490197, b: 0.3764706, a: 0}\n", mutatedYaml);
                Assert.Contains("    ctime2: 49151\n", mutatedYaml);
                Assert.Contains("    ctime3: 55898\n", mutatedYaml);
                Assert.Contains("    atime1: 65535\n", mutatedYaml);
                Assert.Contains("    atime2: 65535\n", mutatedYaml);

                // 3. Grow-then-shrink control via colorKeys/alphaKeys setters leaves slot 2 intact.
                var shrunk = new Gradient();
                shrunk.SetKeys(
                    new[] { new GradientColorKey(Color.red, 0f), new GradientColorKey(Color.green, 0.5f), new GradientColorKey(Color.blue, 1f) },
                    new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0.4f, 0.5f), new GradientAlphaKey(0.1f, 1f) });
                shrunk.colorKeys = new[] { new GradientColorKey(Color.yellow, 0f), new GradientColorKey(Color.cyan, 1f) };
                shrunk.alphaKeys = new[] { new GradientAlphaKey(0.9f, 0f), new GradientAlphaKey(0.7f, 1f) };
                holder.gradient = shrunk;
                var shrunkYaml = Fields(UnityYamlWriter.Write(new Object[] { holder }));
                Assert.Contains("    key2: {r: 0, g: 0, b: 1, a: 0.1}\n", shrunkYaml);
                Assert.Contains("    ctime2: 65535\n", shrunkYaml);
                Assert.Contains("    atime2: 65535\n", shrunkYaml);
                Assert.Contains("    m_NumColorKeys: 2\n", shrunkYaml);
                Assert.Contains("    m_NumAlphaKeys: 2\n", shrunkYaml);

                // 4. Partial YAML omitting tail slots defaults key2..key7 to zero/clear, not white.
                var partialNode = ParseYamlNode(
                    "gradient:\n" +
                    "  serializedVersion: 2\n" +
                    "  key0: {r: 1, g: 0, b: 0, a: 1}\n" +
                    "  key1: {r: 0, g: 0, b: 1, a: 0.5}\n" +
                    "  ctime0: 0\n" +
                    "  ctime1: 65535\n" +
                    "  atime0: 0\n" +
                    "  atime1: 65535\n" +
                    "  m_NumColorKeys: 2\n" +
                    "  m_NumAlphaKeys: 2\n");
                var partial = BuiltinReaders.Gradient(partialNode.Get("gradient"));
                Assert.Equal(default, partial.RawKeyAt(2));
                Assert.Equal(0, partial.RawColorTimeAt(2));
                Assert.Equal(0, partial.RawAlphaTimeAt(2));
            }
            finally
            {
                Object.DestroyImmediate(holder);
            }
        }

        sealed class UnresolvedReferenceResolver : IReferenceResolver
        {
            public Object Resolve(ObjectRef reference, Type expected) => null;
        }

        static YNode ParseYamlNode(string yaml)
        {
            var docs = UnityYamlText.Parse("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &1\nMonoBehaviour:\n" + IndentTwoSpaces(yaml));
            Assert.Single(docs);
            return docs[0].Body.ToNode();
        }

        static string IndentTwoSpaces(string yaml)
        {
            var lines = yaml.Split('\n');
            var sb = new System.Text.StringBuilder(yaml.Length + lines.Length * 2);
            foreach (var line in lines)
                if (line.Length > 0) sb.Append("  ").Append(line).Append('\n');
            return sb.ToString();
        }
    }
}
