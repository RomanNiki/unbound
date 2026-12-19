using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Unbound.UIElements;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Localization.Tables
{
    internal struct TestLocalizationTableStub
    {
        internal string Raw;
    }
}

namespace UnityEngine.Tests
{
    public sealed class StandaloneDesktopPackRuntimeTests
    {
        [Fact]
        public void ScriptedArtifactReader_RoundTripsCompressedSiczHierarchyWithSortingGroupAndSprite()
        {
            const string guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            var root = new GameObject("HeroRoot");
            var child = new GameObject("HeroSprite");
            child.transform.SetParent(root.transform, false);

            var group = root.AddComponent<SortingGroup>();
            group.sortingLayerID = 42;
            group.sortingOrder = 7;
            group.sortAtRoot = true;

            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            tex.name = "HeroAtlas";
            tex.SetPixel(0, 0, Color.red);
            tex.Apply(false, false);

            var sprite = Sprite.Create(tex, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = "HeroBody";

            var sr = child.AddComponent<SpriteRenderer>();
            sr.sprite = sprite;

            var file = new LoadedFile
            {
                Guid = guid,
                Path = "Assets/Characters/Hero.psb",
                MainObject = root,
            };
            file.Objects[100] = root;
            file.Objects[101] = root.transform;
            file.Objects[102] = group;
            file.Objects[200] = child;
            file.Objects[201] = child.transform;
            file.Objects[202] = sr;
            file.Objects[300] = tex;
            file.Objects[301] = sprite;

            LoadedFile restored = null;
            try
            {
                bool ok = ScriptedArtifactObjectCodec.TrySerialize(
                    file,
                    file.Path,
                    guid,
                    out byte[] rawPayload,
                    out _,
                    out string skipReason);
                Assert.True(ok, skipReason);
                Assert.NotNull(rawPayload);

                // Verify Exported Prefab YAML also succeeds with SortingGroup.WriteSerialized.
                string hierarchyYaml = ImportedPrefabDocuments.Write(file, root);
                Assert.Contains("SortingGroup:", hierarchyYaml);
                Assert.Contains("m_SortingLayerID: 42", hierarchyYaml);
                Assert.Contains("m_SortingOrder: 7", hierarchyYaml);
                Assert.Contains("m_SortAtRoot: 1", hierarchyYaml);

                // Verify SICZ compression + transparent deserialization + publish hook.
                byte[] compressed = ScriptedArtifactReader.CompressPayload(rawPayload);
                Assert.True(compressed.Length <= rawPayload.Length);

                LoadedFile published = null;
                bool readOk = ScriptedArtifactReader.TryDeserialize(
                    compressed,
                    file.Path,
                    guid,
                    out restored,
                    out string readError,
                    f => published = f);
                Assert.True(readOk, readError);
                Assert.Same(restored, published);

                var restoredRoot = Assert.IsType<GameObject>(restored.MainObject);
                Assert.Equal("HeroRoot", restoredRoot.name);
                var restoredGroup = restoredRoot.GetComponent<SortingGroup>();
                Assert.NotNull(restoredGroup);
                Assert.Equal(42, restoredGroup.sortingLayerID);
                Assert.Equal(7, restoredGroup.sortingOrder);
                Assert.True(restoredGroup.sortAtRoot);

                var restoredSr = restoredRoot.GetComponentInChildren<SpriteRenderer>();
                Assert.NotNull(restoredSr);
                Assert.NotNull(restoredSr.sprite);
                Assert.Equal("HeroBody", restoredSr.sprite.name);
                Assert.NotNull(restoredSr.sprite.texture);
                Assert.Equal(4, restoredSr.sprite.texture.width);
            }
            finally
            {
                if (restored != null)
                {
                    foreach (var obj in restored.Objects.Values)
                        if (obj != null && !(obj is Component)) Object.DestroyImmediate(obj);
                }
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(sprite);
                Object.DestroyImmediate(tex);
            }
        }

        [Fact]
        public void ScriptedArtifactReader_RejectsCorruptSiczPayload()
        {
            byte[] corrupt = { (byte)'S', (byte)'I', (byte)'C', (byte)'Z', 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0 };
            bool ok = ScriptedArtifactReader.TryDeserialize(corrupt, "Assets/Bad.psb", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", out var file, out var error);
            Assert.False(ok);
            Assert.Null(file);
            Assert.NotNull(error);
        }

        [Fact]
        public void ScriptedArtifactReader_RejectsOversizedSiczPayload()
        {
            var raw = new byte[4096];
            raw[0] = (byte)'S'; raw[1] = (byte)'I'; raw[2] = (byte)'C'; raw[3] = (byte)'O';
            byte[] compressed = ScriptedArtifactReader.CompressPayload(raw);
            Assert.True(compressed.Length < raw.Length);
            bool ok = ScriptedArtifactReader.TryUnwrapPayload(compressed, 512, out var unwrapped, out var error);
            Assert.False(ok);
            Assert.Null(unwrapped);
            Assert.Contains("exceeds limit", error);
        }

        [Fact]
        public void UxmlAttributeValues_UnknownNonLocalizationStructStillReportsProblem()
        {
            string problem = UxmlAttributeValues.Problem(typeof(UnityEngine.Localization.Tables.TestLocalizationTableStub), "TestElement", "stub");
            Assert.NotNull(problem);
            Assert.Contains("unknown type", problem);
        }
    }
}
