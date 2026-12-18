using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("EngineState")]
    public class DeferredPrefabHydrationTests
    {
        static List<YDocument> BuildSyntheticPrefabDocs(long rootGoId, long rootTrId, long childGoId, long childTrId, long boxColliderId)
        {
            var rootGo = YNode.MakeMap(
                ("m_Name", YNode.MakeScalar("EnemyBoss")),
                ("m_IsActive", YNode.MakeScalar("1")),
                ("m_Layer", YNode.MakeScalar("7")),
                ("m_TagString", YNode.MakeScalar("Player")),
                ("m_Component", new YNode
                {
                    Kind = YKind.Seq,
                    Items = new[]
                    {
                        YNode.MakeMap(("component", YNode.MakeMap(("fileID", YNode.MakeScalar(rootTrId.ToString()))))),
                        YNode.MakeMap(("component", YNode.MakeMap(("fileID", YNode.MakeScalar(boxColliderId.ToString()))))),
                    },
                }));
            var rootTr = YNode.MakeMap(
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(rootGoId.ToString())))),
                ("m_Father", YNode.MakeMap(("fileID", YNode.MakeScalar("0")))),
                ("m_Children", new YNode
                {
                    Kind = YKind.Seq,
                    Items = new[] { YNode.MakeMap(("fileID", YNode.MakeScalar(childTrId.ToString()))) },
                }),
                ("m_LocalPosition", YNode.MakeMap(("x", YNode.MakeScalar("1")), ("y", YNode.MakeScalar("2")), ("z", YNode.MakeScalar("3")))),
                ("m_LocalRotation", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("0")), ("z", YNode.MakeScalar("0")), ("w", YNode.MakeScalar("1")))),
                ("m_LocalScale", YNode.MakeMap(("x", YNode.MakeScalar("1")), ("y", YNode.MakeScalar("1")), ("z", YNode.MakeScalar("1")))));
            var childGo = YNode.MakeMap(
                ("m_Name", YNode.MakeScalar("WeaponSocket")),
                ("m_IsActive", YNode.MakeScalar("1")),
                ("m_Layer", YNode.MakeScalar("0")),
                ("m_TagString", YNode.MakeScalar("Untagged")),
                ("m_Component", new YNode
                {
                    Kind = YKind.Seq,
                    Items = new[] { YNode.MakeMap(("component", YNode.MakeMap(("fileID", YNode.MakeScalar(childTrId.ToString()))))) },
                }));
            var childTr = YNode.MakeMap(
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(childGoId.ToString())))),
                ("m_Father", YNode.MakeMap(("fileID", YNode.MakeScalar(rootTrId.ToString())))),
                ("m_Children", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() }),
                ("m_LocalPosition", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("1.5")), ("z", YNode.MakeScalar("0")))),
                ("m_LocalRotation", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("0")), ("z", YNode.MakeScalar("0")), ("w", YNode.MakeScalar("1")))),
                ("m_LocalScale", YNode.MakeMap(("x", YNode.MakeScalar("1")), ("y", YNode.MakeScalar("1")), ("z", YNode.MakeScalar("1")))));
            var box = YNode.MakeMap(
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(rootGoId.ToString())))),
                ("m_Enabled", YNode.MakeScalar("1")),
                ("m_Size", YNode.MakeMap(("x", YNode.MakeScalar("2")), ("y", YNode.MakeScalar("3")), ("z", YNode.MakeScalar("4")))));
            return new List<YDocument>
            {
                new YDocument { ClassId = 1, FileId = rootGoId, TypeName = "GameObject", Body = rootGo },
                new YDocument { ClassId = 4, FileId = rootTrId, TypeName = "Transform", Body = rootTr },
                new YDocument { ClassId = 1, FileId = childGoId, TypeName = "GameObject", Body = childGo },
                new YDocument { ClassId = 4, FileId = childTrId, TypeName = "Transform", Body = childTr },
                new YDocument { ClassId = 65, FileId = boxColliderId, TypeName = "BoxCollider", Body = box },
            };
        }

        [Fact]
        public void DeferredPrefabRootSkipsDecodeUntilAccessedAndPreservesIdentityOnInstantiate()
        {
            const string guid = "22222222222222222222222222222222";
            const long rootGoId = 100001;
            const long rootTrId = 400001;
            const long childGoId = 100002;
            const long childTrId = 400002;
            const long boxId = 6500001;

            var docs = BuildSyntheticPrefabDocs(rootGoId, rootTrId, childGoId, childTrId, boxId);
            int loadCalls = 0;

            var prevAllow = AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests;
            var prevInfo = AssetDatabaseRuntime.InfoOverride;
            var prevDocs = Native.DocumentLoaderOverride;
            try
            {
                AssetDatabaseRuntime.Clear();
                AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests = true;
                AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = guid,
                        Path = "Assets/Prefabs/Boss_v2.prefab",
                        Kind = "prefab",
                        MainFileId = rootGoId,
                        MainName = "EnemyBoss",
                    }
                    : null;
                Native.DocumentLoaderOverride = key =>
                {
                    if (string.Equals(key, guid, StringComparison.OrdinalIgnoreCase))
                    {
                        loadCalls++;
                        return docs;
                    }
                    return null;
                };

                // 1. Loading the prefab root returns a stub without decoding documents; name works without hydration.
                var prefab = AssetDatabaseRuntime.Load(guid, rootGoId, typeof(GameObject)) as GameObject;
                Assert.NotNull(prefab);
                Assert.Equal(0, loadCalls);
                Assert.Equal("EnemyBoss", prefab.name);
                Assert.Equal(0, loadCalls);
                int stubId = prefab.GetInstanceID();

                // Second lookup returns the exact same stub without hydrating.
                var prefabAgain = AssetDatabaseRuntime.Load(guid, rootGoId, typeof(GameObject)) as GameObject;
                Assert.Same(prefab, prefabAgain);
                Assert.Equal(0, loadCalls);

                // 2. Instantiating hydrates the prefab in place and clones the full hierarchy & components.
                var clone = Object.Instantiate(prefab);
                try
                {
                    Assert.Equal(1, loadCalls);
                    Assert.Equal(stubId, prefab.GetInstanceID());
                    Assert.Equal(7, prefab.layer);
                    Assert.Equal("Player", prefab.tag);
                    Assert.NotNull(prefab.GetComponent<BoxCollider>());
                    Assert.Equal(1, prefab.transform.childCount);
                    Assert.Equal("WeaponSocket", prefab.transform.GetChild(0).name);

                    Assert.NotNull(clone);
                    Assert.Equal("EnemyBoss(Clone)", clone.name);
                    Assert.Equal(7, clone.layer);
                    Assert.Equal("Player", clone.tag);
                    var cloneBox = clone.GetComponent<BoxCollider>();
                    Assert.NotNull(cloneBox);
                    Assert.Equal(new Vector3(2f, 3f, 4f), cloneBox.size);
                    Assert.Equal(1, clone.transform.childCount);
                    Assert.Equal("WeaponSocket", clone.transform.GetChild(0).name);
                    Assert.Equal(new Vector3(0f, 1.5f, 0f), clone.transform.GetChild(0).localPosition);
                }
                finally
                {
                    if (clone != null) Object.DestroyImmediate(clone);
                }
            }
            finally
            {
                AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests = prevAllow;
                Native.DocumentLoaderOverride = prevDocs;
                AssetDatabaseRuntime.InfoOverride = prevInfo;
                AssetDatabaseRuntime.Clear();
            }
        }

        [Fact]
        public void AccessingComponentOrChildRefHydratesDeferredPrefabInPlace()
        {
            const string guid = "33333333333333333333333333333333";
            const long rootGoId = 100010;
            const long rootTrId = 400010;
            const long childGoId = 100011;
            const long childTrId = 400011;
            const long boxId = 6500010;

            var docs = BuildSyntheticPrefabDocs(rootGoId, rootTrId, childGoId, childTrId, boxId);
            int loadCalls = 0;

            var prevAllow = AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests;
            var prevInfo = AssetDatabaseRuntime.InfoOverride;
            var prevDocs = Native.DocumentLoaderOverride;
            try
            {
                AssetDatabaseRuntime.Clear();
                AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests = true;
                AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = guid,
                        Path = "Assets/Prefabs/EnemyBoss.prefab",
                        Kind = "prefab",
                        MainFileId = rootGoId,
                    }
                    : null;
                Native.DocumentLoaderOverride = key =>
                {
                    if (string.Equals(key, guid, StringComparison.OrdinalIgnoreCase))
                    {
                        loadCalls++;
                        return docs;
                    }
                    return null;
                };

                var prefab = AssetDatabaseRuntime.Load(guid, rootGoId, typeof(GameObject)) as GameObject;
                Assert.NotNull(prefab);
                Assert.Equal(0, loadCalls);

                // Resolving a component on the deferred prefab triggers in-place hydration and preserves root reference.
                var box = AssetDatabaseRuntime.Load(guid, boxId, typeof(BoxCollider)) as BoxCollider;
                Assert.NotNull(box);
                Assert.Equal(1, loadCalls);
                Assert.Same(prefab, box.gameObject);
                Assert.Same(box, prefab.GetComponent<BoxCollider>());
            }
            finally
            {
                AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests = prevAllow;
                Native.DocumentLoaderOverride = prevDocs;
                AssetDatabaseRuntime.InfoOverride = prevInfo;
                AssetDatabaseRuntime.Clear();
            }
        }

        [Fact]
        public void AccessingTransformOrPropertiesHydratesDeferredPrefabAndFallsBackToStemName()
        {
            const string guid = "44444444444444444444444444444444";
            const long rootGoId = 100020;
            const long rootTrId = 400020;
            const long childGoId = 100021;
            const long childTrId = 400021;
            const long boxId = 6500020;

            var docs = BuildSyntheticPrefabDocs(rootGoId, rootTrId, childGoId, childTrId, boxId);
            int loadCalls = 0;

            var prevAllow = AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests;
            var prevInfo = AssetDatabaseRuntime.InfoOverride;
            var prevDocs = Native.DocumentLoaderOverride;
            try
            {
                AssetDatabaseRuntime.Clear();
                AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests = true;
                AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = guid,
                        Path = "Assets/Prefabs/EnemyBoss.prefab",
                        Kind = "prefab",
                        MainFileId = rootGoId,
                        MainName = null,
                    }
                    : null;
                Native.DocumentLoaderOverride = key =>
                {
                    if (string.Equals(key, guid, StringComparison.OrdinalIgnoreCase))
                    {
                        loadCalls++;
                        return docs;
                    }
                    return null;
                };

                var prefab = AssetDatabaseRuntime.Load(guid, rootGoId, typeof(GameObject)) as GameObject;
                Assert.NotNull(prefab);
                Assert.Equal(0, loadCalls);
                // Name falls back to file stem and activeInHierarchy is always false on prefab assets without hydrating.
                Assert.Equal("EnemyBoss", prefab.name);
                Assert.False(prefab.activeInHierarchy);
                Assert.Equal(0, loadCalls);

                // Accessing transform hydrates on demand.
                Assert.Equal(new Vector3(1f, 2f, 3f), prefab.transform.localPosition);
                Assert.Equal(1, loadCalls);
                Assert.True(prefab.activeSelf);
                Assert.Equal(7, prefab.layer);
                Assert.Equal("Player", prefab.tag);
                Assert.Equal(1, loadCalls);
            }
            finally
            {
                AssetDatabaseRuntime.s_AllowDeferredPrefabsForTests = prevAllow;
                Native.DocumentLoaderOverride = prevDocs;
                AssetDatabaseRuntime.InfoOverride = prevInfo;
                AssetDatabaseRuntime.Clear();
            }
        }
    }
}
