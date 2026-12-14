using System.Linq;
using Unbound.Runtime;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>A SerializedObject over a TextureImporter iterates the importer's native tree over
    /// its .meta section, and an applied edit goes back into the section under the .meta's names
    /// (tests/projects/importerserialized measures the Unity 6000.0.71f1 Editor).</summary>
    [Collection("EditorState")]
    public sealed class ImporterSerializedObjectTests
    {
        const string SheetMeta =
            "TextureImporter:\n" +
            "  internalIDToNameTable:\n" +
            "  - first:\n      213: 1001\n    second: a\n" +
            "  externalObjects: {}\n" +
            "  serializedVersion: 13\n" +
            "  mipmaps:\n    mipMapMode: 0\n    enableMipMap: 1\n    sRGBTexture: 1\n" +
            "  spriteMode: 2\n  spritePixelsToUnits: 100\n  textureType: 8\n" +
            "  spriteSheet:\n" +
            "    serializedVersion: 2\n" +
            "    sprites:\n" +
            "    - serializedVersion: 2\n      name: a\n      rect:\n        serializedVersion: 2\n        x: 0\n        y: 0\n        width: 32\n        height: 32\n" +
            "      alignment: 0\n      pivot: {x: 0.5, y: 0.5}\n      spriteID: 0123456789abcdef0123456789abcdef\n      internalID: 11\n" +
            "    - serializedVersion: 2\n      name: b\n      rect:\n        serializedVersion: 2\n        x: 32\n        y: 0\n        width: 32\n        height: 32\n" +
            "      alignment: 9\n      pivot: {x: 0.25, y: 0.75}\n      spriteID: fedcba9876543210fedcba9876543210\n      internalID: 22\n" +
            "    nameFileIdTable:\n      a: 11\n      b: 22\n" +
            "  userData: \n";

        static TextureImporter Sheet() => (TextureImporter)AssetImporter.FromMeta("Assets/Sheet.png", "9123456789abcdef0123456789abcdef", "TextureImporter",
            TestYaml.DocumentBody(SheetMeta));

        /// <summary>Importer type trees are measured for 6000.0 only: under another family a
        /// SerializedObject of an importer has none of their properties, and that is recorded as not
        /// implemented instead of passing silently; back under the measured family the same importer
        /// class reads its tree again. An importer class without a measured tree reflects in every
        /// family and is not reported.</summary>
        [Fact]
        public void AnotherFamilysImporterPropertiesAreUnmeasuredAndSaid()
        {
            static int Said(string type) => Unbound.Runtime.Stubs.HitReport()
                .Where(h => h.Key == Unbound.Runtime.ImporterTypeTree.UnmeasuredNotice(type)).Select(h => h.Value).SingleOrDefault();
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                int before = Said("TextureImporter");
                Assert.Null(new SerializedObject(Sheet()).FindProperty("m_SpritePixelsToUnits"));
                Assert.Equal(before + 1, Said("TextureImporter"));
                var other = AssetImporter.FromMeta("Assets/Other.bin", "a123456789abcdef0123456789abcdef", "DefaultImporter", TestYaml.DocumentBody("DefaultImporter:\n  externalObjects: {}\n  userData: \n"));
                new SerializedObject(other);
                Assert.Equal(0, Said("DefaultImporter"));
            }
            using (TestRelease.Pin(TestRelease.Measured))
            {
                int before = Said("TextureImporter");
                Assert.NotNull(new SerializedObject(Sheet()).FindProperty("m_SpritePixelsToUnits"));
                Assert.Equal(before, Said("TextureImporter"));
            }
        }

        /// <summary>Red before the importer's tree: the SerializedObject reflected over the managed
        /// importer and had no m_SpriteSheet (the 2D sprite data provider threw).</summary>
        [Fact]
        public void TheSpriteSheetAndGroupedFieldsReadUnderTheTreesNames()
        {
            // Measured on 6000.0 (other families keep their earlier, unmeasured behaviour).
            using var release = TestRelease.Pin(TestRelease.Measured);
            var so = new SerializedObject(Sheet());
            var sprites = so.FindProperty("m_SpriteSheet.m_Sprites");
            Assert.NotNull(sprites);
            Assert.Equal(2, sprites.arraySize);
            Assert.Equal("b", so.FindProperty("m_SpriteSheet.m_Sprites.Array.data[1].m_Name").stringValue);
            Assert.Equal(new Rect(32, 0, 32, 32), so.FindProperty("m_SpriteSheet.m_Sprites.Array.data[1].m_Rect").rectValue);
            Assert.Equal(new Vector2(0.25f, 0.75f), so.FindProperty("m_SpriteSheet.m_Sprites.Array.data[1].m_Pivot").vector2Value);
            Assert.Equal(22L, so.FindProperty("m_SpriteSheet.m_Sprites.Array.data[1].m_InternalID").longValue);
            Assert.Equal("fedcba9876543210fedcba9876543210", so.FindProperty("m_SpriteSheet.m_Sprites.Array.data[1].m_SpriteID").stringValue);
            // A map with plain keys reads as pairs; a field of the .meta's mipmaps group at the top.
            Assert.Equal(2, so.FindProperty("m_SpriteSheet.m_NameFileIdTable").arraySize);
            Assert.Equal("a", so.FindProperty("m_SpriteSheet.m_NameFileIdTable.Array.data[0].first").stringValue);
            Assert.Equal(11L, so.FindProperty("m_SpriteSheet.m_NameFileIdTable.Array.data[0].second").longValue);
            Assert.Equal(1, so.FindProperty("m_EnableMipMap").intValue);
            // A pair written as its one entry ({213: 1001}).
            Assert.Equal(213, so.FindProperty("m_InternalIDToNameTable.Array.data[0].first.first").intValue);
            Assert.Equal(1001L, so.FindProperty("m_InternalIDToNameTable.Array.data[0].first.second").longValue);
            Assert.Equal("a", so.FindProperty("m_InternalIDToNameTable.Array.data[0].second").stringValue);
        }

        [Fact]
        public void AnAppliedEditGoesBackUnderTheMetasNames()
        {
            // Measured on 6000.0 (other families keep their earlier, unmeasured behaviour).
            using var release = TestRelease.Pin(TestRelease.Measured);
            var importer = Sheet();
            var so = new SerializedObject(importer);
            so.FindProperty("m_SpriteSheet.m_Sprites.Array.data[1].m_Name").stringValue = "renamed";
            so.FindProperty("m_SpritePixelsToUnits").floatValue = 64;
            so.FindProperty("m_EnableMipMap").intValue = 0;
            so.FindProperty("m_InternalIDToNameTable.Array.data[0].second").stringValue = "first";
            Assert.True(so.ApplyModifiedPropertiesWithoutUndo());

            Assert.True(importer.m_SettingsChanged);
            Assert.Equal(64f, importer.spritePixelsPerUnit);
            var section = importer.m_Settings;
            Assert.Equal("renamed", MetaSettings.Find(section, "spriteSheet.sprites").Items[1].Get("name").AsString());
            // What the tree does not have stays: the elements' serializedVersion, the group.
            Assert.Equal("2", MetaSettings.Find(section, "spriteSheet.sprites").Items[1].Get("serializedVersion").AsString());
            Assert.Equal("0", MetaSettings.Find(section, "mipmaps.enableMipMap").AsString());
            Assert.Null(section.Get("enableMipMap"));
            var entry = MetaSettings.Find(section, "internalIDToNameTable").Items[0];
            Assert.Equal(new[] { "213" }, entry.Get("first").Keys);
            Assert.Equal("1001", entry.Get("first").Get("213").AsString());
            Assert.Equal("first", entry.Get("second").AsString());
            // Nothing under the tree's names and nothing of the import's output reaches the section.
            Assert.DoesNotContain(section.Keys, k => k.StartsWith("m_") || k == "output" || k == "usedFileIDs");
            Assert.Equal("renamed", new SerializedObject(importer).FindProperty("m_SpriteSheet.m_Sprites.Array.data[1].m_Name").stringValue);
        }

        [Fact]
        public void HexEncodedSpriteIndicesDecodeDirectlyAndLazyStringCharsMaterializeOnDemand()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            const string metaWithHex =
                "TextureImporter:\n" +
                "  serializedVersion: 13\n" +
                "  spriteMode: 2\n  textureType: 8\n" +
                "  spriteSheet:\n" +
                "    serializedVersion: 2\n" +
                "    sprites:\n" +
                "    - serializedVersion: 2\n      name: hero\n" +
                "      rect:\n        serializedVersion: 2\n        x: 0\n        y: 0\n        width: 16\n        height: 16\n" +
                "      indices: 000000000100000002000000ff000000\n" +
                "      spriteID: 0123456789abcdef0123456789abcdef\n" +
                "      internalID: 11\n";
            var importer = (TextureImporter)AssetImporter.FromMeta("Assets/Hero.png", "8123456789abcdef0123456789abcdef",
                "TextureImporter", TestYaml.DocumentBody(metaWithHex));
            var so = new SerializedObject(importer);

            var indices = so.FindProperty("m_SpriteSheet.m_Sprites.Array.data[0].m_Indices");
            Assert.NotNull(indices);
            Assert.Equal(4, indices.arraySize);
            Assert.Equal(0, indices.GetArrayElementAtIndex(0).intValue);
            Assert.Equal(1, indices.GetArrayElementAtIndex(1).intValue);
            Assert.Equal(2, indices.GetArrayElementAtIndex(2).intValue);
            Assert.Equal(255, indices.GetArrayElementAtIndex(3).intValue);

            var nameProp = so.FindProperty("m_SpriteSheet.m_Sprites.Array.data[0].m_Name");
            Assert.Equal("hero", nameProp.stringValue);
            Assert.False(nameProp.hasVisibleChildren);
            Assert.Equal(4, nameProp.arraySize);
            Assert.Equal((sbyte)'h', nameProp.GetArrayElementAtIndex(0).intValue);
            Assert.Equal((sbyte)'o', nameProp.GetArrayElementAtIndex(3).intValue);

            nameProp.stringValue = "boss!";
            Assert.Equal(5, nameProp.arraySize);
            Assert.Equal((sbyte)'!', nameProp.GetArrayElementAtIndex(4).intValue);
        }

        sealed class SyntheticTypeTreeTarget : ITypeTreeTarget
        {
            public TypeTreeNode[] Tree { get; set; }
            public YText Body { get; set; }
            public string RootTypeName => "SyntheticTarget";
            public UnityEngine.Object Resolve(ObjectRef reference) => null;
            public ObjectRef Reference(UnityEngine.Object o) => default;
            public void Applied() { }
        }

        static TypeTreeNode HexArraySchema(string fieldName, string elementTypeName, SerializedPropertyType elementPropType) =>
            new TypeTreeNode
            {
                Name = fieldName,
                TypeName = "vector",
                Type = SerializedPropertyType.Generic,
                Children = new[]
                {
                    new TypeTreeNode
                    {
                        Name = "Array",
                        TypeName = "Array",
                        Type = SerializedPropertyType.Generic,
                        Children = new[]
                        {
                            new TypeTreeNode { Name = "size", TypeName = "int", Type = SerializedPropertyType.ArraySize },
                            new TypeTreeNode { Name = "data", TypeName = elementTypeName, Type = elementPropType },
                        },
                    },
                },
            };

        [Fact]
        public void TryBuildHexArrayHandlesAllScalarTypesEmptyTruncatedAndMalformedRollback()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var body = YText.Map();
            // Empty hex string -> 0 elements.
            body.Add("emptyInts", YText.Scalar(""));
            // Odd/truncated trailing hex bytes: 11 hex chars for 4-byte int -> 1 element (0x0000002a = 42); 3 hex chars -> 0 elements.
            body.Add("truncatedInts", YText.Scalar("2a000000fff"));
            body.Add("shortInts", YText.Scalar("fff"));
            // Malformed hex on second element -> rolls back partial fast-decoded element and falls back cleanly without duplicating element 0.
            body.Add("malformedInts", YText.Scalar("07000000ZZZZ"));
            // Scalar types: float (1.5f = 0x3fc00000 -> 0000c03f), double (-2.25 = 0xc002000000000000 -> 00000000000002c0),
            // short (-2 = 0xfffe -> feff), sbyte (-5 = 0xfb), bool (00, 01, 02), UInt64 (0x0102030405060708).
            body.Add("floats", YText.Scalar("0000c03f"));
            body.Add("doubles", YText.Scalar("00000000000002c0"));
            body.Add("shorts", YText.Scalar("feff0500"));
            body.Add("sbytes", YText.Scalar("fb03"));
            body.Add("bools", YText.Scalar("000102"));
            body.Add("ulongs", YText.Scalar("0807060504030201"));

            var target = new SyntheticTypeTreeTarget
            {
                Body = body,
                Tree = new[]
                {
                    HexArraySchema("emptyInts", "int", SerializedPropertyType.Integer),
                    HexArraySchema("truncatedInts", "int", SerializedPropertyType.Integer),
                    HexArraySchema("shortInts", "int", SerializedPropertyType.Integer),
                    HexArraySchema("malformedInts", "int", SerializedPropertyType.Integer),
                    HexArraySchema("floats", "float", SerializedPropertyType.Float),
                    HexArraySchema("doubles", "double", SerializedPropertyType.Float),
                    HexArraySchema("shorts", "short", SerializedPropertyType.Integer),
                    HexArraySchema("sbytes", "SInt8", SerializedPropertyType.Integer),
                    HexArraySchema("bools", "bool", SerializedPropertyType.Boolean),
                    HexArraySchema("ulongs", "UInt64", SerializedPropertyType.Integer),
                },
            };

            var root = TypeTreeSerialized.BuildRoot(target, null);

            var empty = SerializedTree.Find(root, "emptyInts");
            Assert.Equal(0, empty.Children[0].Children.Count - 1);

            var truncated = SerializedTree.Find(root, "truncatedInts");
            Assert.Equal(1, truncated.Children[0].Children.Count - 1);
            Assert.Equal(42, truncated.Children[0].Children[1].Value);

            var tooShort = SerializedTree.Find(root, "shortInts");
            Assert.Equal(0, tooShort.Children[0].Children.Count - 1);

            // Rollback must leave exactly the 1 valid element from Items() fallback, not 2.
            var malformed = SerializedTree.Find(root, "malformedInts");
            Assert.Equal(1, malformed.Children[0].Children.Count - 1);
            Assert.Equal(7, malformed.Children[0].Children[1].Value);

            Assert.Equal(1.5f, SerializedTree.Find(root, "floats.Array.data[0]").Value);
            Assert.Equal(-2.25d, SerializedTree.Find(root, "doubles.Array.data[0]").Value);
            Assert.Equal((short)-2, SerializedTree.Find(root, "shorts.Array.data[0]").Value);
            Assert.Equal((short)5, SerializedTree.Find(root, "shorts.Array.data[1]").Value);
            Assert.Equal((sbyte)-5, SerializedTree.Find(root, "sbytes.Array.data[0]").Value);
            Assert.Equal((sbyte)3, SerializedTree.Find(root, "sbytes.Array.data[1]").Value);
            Assert.Equal(false, SerializedTree.Find(root, "bools.Array.data[0]").Value);
            Assert.Equal(true, SerializedTree.Find(root, "bools.Array.data[1]").Value);
            Assert.Equal(true, SerializedTree.Find(root, "bools.Array.data[2]").Value);
            Assert.Equal(0x0102030405060708UL, SerializedTree.Find(root, "ulongs.Array.data[0]").Value);
        }

        [Fact]
        public void BuildRootBodyIndexWithOverSixteenKeysMatchesYTextFirstWinOnDuplicates()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var body = YText.Map();
            for (int i = 0; i < 18; i++)
                body.Add("k" + i, YText.Scalar(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            // Duplicate k5 after the first occurrence; YText.Get returns the first entry ("5").
            body.Add("k5", YText.Scalar("999"));
            Assert.Equal("5", body.Get("k5").Text);

            var tree = new TypeTreeNode[18];
            for (int i = 0; i < 18; i++)
                tree[i] = new TypeTreeNode { Name = "k" + i, TypeName = "int", Type = SerializedPropertyType.Integer };

            var root = TypeTreeSerialized.BuildRoot(new SyntheticTypeTreeTarget { Body = body, Tree = tree }, null);
            Assert.Equal(5, SerializedTree.Find(root, "k5").Value);
            Assert.Equal(17, SerializedTree.Find(root, "k17").Value);
        }

        sealed class StringArrayHolder : ScriptableObject
        {
            public string[] Labels = new[] { "alpha", "beta" };
        }

        [Fact]
        public void DeferredStringCharsPreserveUnmeasuredSemanticsPropagateHiddenAndCloneCleanly()
        {
            // Unmeasured release control (6000.3.0f1): managed string + TypeTree deferred string
            // must preserve hasVisibleChildren identically before and after materialization.
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                var unmeasuredObj = ScriptableObject.CreateInstance<StringArrayHolder>();
                var so = new SerializedObject(unmeasuredObj);
                var elem0 = so.FindProperty("Labels.Array.data[0]");
                Assert.Equal("alpha", elem0.stringValue);
                Assert.False(elem0.hasVisibleChildren);
                Assert.Equal(5, elem0.arraySize);

                var ttBody = YText.Map();
                ttBody.Add("m_Label", YText.Scalar("abc"));
                var ttTree = new[]
                {
                    new TypeTreeNode { Name = "m_Label", TypeName = "string", Type = SerializedPropertyType.String },
                };
                var ttRoot = TypeTreeSerialized.BuildRoot(new SyntheticTypeTreeTarget { Body = ttBody, Tree = ttTree }, null);
                var ttNode = SerializedTree.Find(ttRoot, "m_Label");
                Assert.True(ttNode.PendingStringChars);
                Assert.True(SerializedTree.HasVisibleChildren(ttNode));
                Assert.True(ttNode.PendingStringChars);
                _ = ttNode.Children; // force materialization
                Assert.False(ttNode.PendingStringChars);
                Assert.True(SerializedTree.HasVisibleChildren(ttNode));
            }

            // Measured release: hidden deferred strings propagate Hidden when materialized,
            // and cloning/inserting an array element with deferred strings keeps paths & values valid.
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var hiddenTree = new[]
                {
                    new TypeTreeNode { Name = "m_Secret", TypeName = "string", Type = SerializedPropertyType.String, Hidden = true },
                };
                var hiddenBody = YText.Map();
                hiddenBody.Add("m_Secret", YText.Scalar("hi"));
                var hiddenRoot = TypeTreeSerialized.BuildRoot(new SyntheticTypeTreeTarget { Body = hiddenBody, Tree = hiddenTree }, null);
                var secretNode = SerializedTree.Find(hiddenRoot, "m_Secret");
                Assert.True(secretNode.PendingStringChars);
                SerializedTree.PropagateHidden(secretNode);
                Assert.True(secretNode.PendingStringChars);
                // Materializing now must inherit Hidden on the container, size, and every char child.
                var arrayContainer = secretNode.Children[0];
                Assert.True(arrayContainer.Hidden);
                foreach (var child in arrayContainer.Children)
                    Assert.True(child.Hidden);

                var holder = ScriptableObject.CreateInstance<StringArrayHolder>();
                var so = new SerializedObject(holder);
                var labels = so.FindProperty("Labels");
                var first = labels.GetArrayElementAtIndex(0);
                // Checking hasChildren and arraySize on a deferred string must not fail and returns exact values.
                Assert.True(first.hasChildren);
                Assert.False(first.hasVisibleChildren);
                Assert.Equal(5, first.arraySize);
                Assert.True(SerializedTree.Find(so.m_UnboundRoot, "Labels.Array.data[0]").PendingStringChars);

                // Duplicating element 0 clones the deferred string and re-paths it without losing content.
                labels.InsertArrayElementAtIndex(0);
                var inserted = labels.GetArrayElementAtIndex(1);
                Assert.Equal("alpha", inserted.stringValue);
                Assert.True(SerializedTree.Find(so.m_UnboundRoot, "Labels.Array.data[1]").PendingStringChars);
                Assert.Equal((sbyte)'a', inserted.GetArrayElementAtIndex(0).intValue);
                Assert.Equal("Labels.Array.data[1].Array.data[0]", inserted.GetArrayElementAtIndex(0).propertyPath);

                // Editing a deferred string and applying preserves changes cleanly.
                labels.GetArrayElementAtIndex(0).stringValue = "gamma";
                Assert.True(so.ApplyModifiedProperties());
                Assert.Equal(new[] { "gamma", "alpha", "beta" }, holder.Labels);
            }
        }

        [Fact]
        public void LazyImporterTypeTreeDefersSiblingsUntilRequestedAndMetaSettingsJsonMatchesSerializer()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var importer = Sheet();
            var so = new SerializedObject(importer);
            var root = so.m_UnboundRoot;

            // Construction defers top-level TypeTree children so single-property lookups stay cheap.
            Assert.True(root.PendingTypeTreeChildren);

            // FindProperty materializes only the targeted top-level child, keeping siblings lazy.
            var sprites = so.FindProperty("m_SpriteSheet.m_Sprites");
            Assert.NotNull(sprites);
            Assert.Equal(2, sprites.arraySize);
            Assert.True(root.PendingTypeTreeChildren);

            // Second lazy lookup + edit + apply writes back cleanly without forcing sibling materialization.
            so.FindProperty("m_SpritePixelsToUnits").floatValue = 128f;
            Assert.True(root.PendingTypeTreeChildren);
            Assert.True(so.ApplyModifiedPropertiesWithoutUndo());
            Assert.Equal(128f, importer.spritePixelsPerUnit);
            Assert.True(root.PendingTypeTreeChildren);

            // Full iteration materializes all remaining top-level fields in schema order.
            var iter = so.GetIterator();
            Assert.True(iter.Next(true));
            Assert.False(root.PendingTypeTreeChildren);
            var topNames = new System.Collections.Generic.List<string>();
            do { topNames.Add(iter.name); } while (iter.Next(false));
            Assert.Contains("m_SpriteSheet", topNames);
            Assert.Contains("m_SpritePixelsToUnits", topNames);
            Assert.Contains("m_EnableMipMap", topNames);

            // Snapshot isolation: direct post-construction mutations on importer stay hidden from
            // lazy FindProperty until Update() detects the change (bumping objectVersion) and refreshes.
            var so2 = new SerializedObject(importer);
            Assert.True(so2.m_UnboundRoot.PendingTypeTreeChildren);
            uint versionBefore = so2.objectVersion;
            importer.spritePixelsPerUnit = 64f;
            importer.userData = "post-mutation";
            Assert.Equal(128f, so2.FindProperty("m_SpritePixelsToUnits").floatValue);
            Assert.Equal("", so2.FindProperty("m_UserData").stringValue);
            Assert.True(so2.m_UnboundRoot.PendingTypeTreeChildren);
            so2.Update();
            Assert.NotEqual(versionBefore, so2.objectVersion);
            Assert.Equal(64f, so2.FindProperty("m_SpritePixelsToUnits").floatValue);
            Assert.Equal("post-mutation", so2.FindProperty("m_UserData").stringValue);

            // MetaSettings.ToJson ASCII fast path matches System.Text.Json.JsonSerializer byte-for-byte
            // across all printable ASCII (0x20..0x7E, including backtick) plus control and Unicode strings.
            for (int ch = 0x20; ch <= 0x7E; ch++)
            {
                var single = ((char)ch).ToString();
                Assert.Equal(
                    System.Text.Json.JsonSerializer.Serialize(single),
                    MetaSettings.ToJson(YNode.MakeScalar(single)));
            }
            var samples = new[]
            {
                "",
                "plain_ascii-123.png",
                "with spaces/and:colons",
                "quotes\"and\\slash`backtick",
                "html<tag>&'plus+sign",
                "ctrl\n\t\r",
                "unicode-é-日本語",
            };
            foreach (var sample in samples)
            {
                Assert.Equal(
                    System.Text.Json.JsonSerializer.Serialize(sample),
                    MetaSettings.ToJson(YNode.MakeScalar(sample)));
            }
        }
    }
}
