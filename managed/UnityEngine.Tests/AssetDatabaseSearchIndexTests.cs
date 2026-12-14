using System;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("EditorState")]
    public sealed class AssetDatabaseSearchIndexTests
    {
        const string SampleListingJson =
            "[" +
            "{\"guid\":\"00000000000000001000000000000000\",\"path\":\"Assets\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000001\",\"path\":\"Assets/Foo\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000002\",\"path\":\"Assets/Foo_Bar\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000003\",\"path\":\"Assets/Foo-Bar\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000004\",\"path\":\"Assets/Foo.Bar\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000005\",\"path\":\"Assets/Foo2\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000006\",\"path\":\"Assets/Foo/Sub\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000010\",\"path\":\"Assets/Foo_Bar/Trap1.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}," +
            "{\"guid\":\"00000000000000000000000000000011\",\"path\":\"Assets/Foo-Bar/Trap2.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}," +
            "{\"guid\":\"00000000000000000000000000000012\",\"path\":\"Assets/Foo.Bar/Trap3.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}," +
            "{\"guid\":\"00000000000000000000000000000013\",\"path\":\"Assets/Foo2/Trap4.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}," +
            "{\"guid\":\"00000000000000000000000000000020\",\"path\":\"Assets/FOO/Sub/First.mat\",\"kind\":\"yaml\",\"labels\":[\"Hero\",\"Ui\"]}," +
            "{\"guid\":\"00000000000000000000000000000021\",\"path\":\"Assets/foo/Second.prefab\",\"kind\":\"prefab\",\"labels\":[\"ui\"]}," +
            "{\"guid\":\"00000000000000000000000000000022\",\"path\":\"Assets/Foo/Third.png\",\"kind\":\"texture\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000023\",\"path\":\"Assets/Foo/Sub/Fourth.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}" +
            "]";

        [Fact]
        public void FolderPrefixBinarySearchExcludesLookalikeSiblingFoldersAndPreservesOrder()
        {
            using var _ = AssetDatabase.ListForTests(SampleListingJson);

            var inFoo = AssetDatabase.FindAssets("", new[] { "Assets/Foo" });
            Assert.Equal(
                new[]
                {
                    "00000000000000000000000000000006",
                    "00000000000000000000000000000020",
                    "00000000000000000000000000000021",
                    "00000000000000000000000000000022",
                    "00000000000000000000000000000023",
                },
                inFoo);

            // Overlapping folders must deduplicate and preserve original listing order.
            var overlapping = AssetDatabase.FindAssets("t:Material", new[] { "Assets/Foo/Sub", "Assets/Foo" });
            Assert.Equal(
                new[]
                {
                    "00000000000000000000000000000020",
                    "00000000000000000000000000000023",
                },
                overlapping);
        }

        [Fact]
        public void TypeBucketsCombineWithNameLabelAndGlobFilters()
        {
            using var _ = AssetDatabase.ListForTests(SampleListingJson);

            Assert.Equal(
                new[] { "00000000000000000000000000000021" },
                AssetDatabase.FindAssets("t:Prefab"));
            Assert.Equal(
                new[] { "00000000000000000000000000000022" },
                AssetDatabase.FindAssets("t:Texture2D"));
            Assert.Equal(
                new[]
                {
                    "00000000000000000000000000000020",
                    "00000000000000000000000000000023",
                },
                AssetDatabase.FindAssets("t:Material l:hero glob:**/Foo/Sub/*.mat"));
            Assert.Equal(
                new[] { "00000000000000000000000000000020" },
                AssetDatabase.FindAssets("first t:Material l:ui"));
        }
    }
}
