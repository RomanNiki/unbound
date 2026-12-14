using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Unbound.Host;
using Unbound.Mcp;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class HierarchyAndPrefabLookupTests : IDisposable
    {
        const uint MagicHierarchy = 0x32484255;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly bool m_PrevPlaying = EditorSession.IsPlaying;
        readonly SceneData m_PrevActive = SceneRegistry.Active;
        readonly Func<string, AssetDatabaseRuntime.AssetInfo> m_PrevInfoOverride = AssetDatabaseRuntime.InfoOverride;
        readonly List<SceneData> m_AddedScenes = new List<SceneData>();
        readonly List<string> m_LoadedGuids = new List<string>();
        readonly List<GameObject> m_CreatedGos = new List<GameObject>();
        readonly List<Object> m_CreatedObjects = new List<Object>();

        public HierarchyAndPrefabLookupTests()
        {
            EditorSession.IsPlaying = false;
        }

        public void Dispose()
        {
            AssetDatabaseRuntime.InfoOverride = m_PrevInfoOverride;
            EditorSession.IsPlaying = m_PrevPlaying;
            for (int i = m_CreatedGos.Count - 1; i >= 0; i--)
                if (m_CreatedGos[i] != null && !m_CreatedGos[i].m_Destroyed)
                    Object.DestroyImmediate(m_CreatedGos[i]);
            for (int i = m_CreatedObjects.Count - 1; i >= 0; i--)
                if (m_CreatedObjects[i] != null && !m_CreatedObjects[i].m_Destroyed)
                    Object.DestroyImmediate(m_CreatedObjects[i], true);
            foreach (var guid in m_LoadedGuids)
            {
                PrefabUtility.InvalidateAssetKind(guid);
                AssetDatabaseRuntime.Invalidate(guid, invalidateArtifactCache: false);
            }
            foreach (var s in m_AddedScenes)
            {
                SceneRegistry.Loaded.Remove(s);
                if (SceneRegistry.Get(s.Handle) != null) SceneRegistry.Forget(s);
            }
            SceneRegistry.Active = m_PrevActive;
            m_Release.Dispose();
        }

        SceneData CreateLoadedScene(string name, string path)
        {
            var s = SceneRegistry.Create(name, path, 0);
            s.IsLoaded = true;
            SceneRegistry.Loaded.Add(s);
            SceneRegistry.Active = s;
            m_AddedScenes.Add(s);
            return s;
        }

        GameObject MakeSceneGo(SceneData scene, string name, Transform parent = null, long fileId = 0)
        {
            var go = new GameObject(name);
            m_CreatedGos.Add(go);
            if (parent != null)
            {
                go.transform.SetParent(parent, false);
            }
            else if (go.m_Scene != scene.Handle)
            {
                SceneRegistry.Get(go.m_Scene)?.Roots.Remove(go);
                go.m_Scene = scene.Handle;
                scene.Roots.Add(go);
            }
            if (fileId != 0)
            {
                scene.FileIds[go] = fileId;
                scene.FileIds[go.m_Transform] = fileId + 1;
            }
            return go;
        }

        GameObject MakeAssetGo(LoadedFile file, string name, Transform parent, long fileId)
        {
            var go = new GameObject(name);
            go.m_IsPrefabAsset = true;
            go.IsPersistentAsset = true;
            go.m_Transform.IsPersistentAsset = true;
            SceneRegistry.Get(go.m_Scene)?.Roots.Remove(go);
            go.m_Scene = default;
            if (parent != null)
            {
                go.m_Transform.m_Parent = parent;
                parent.m_Children.Add(go.m_Transform);
            }
            file.Objects[fileId] = go;
            file.Objects[fileId + 1] = go.m_Transform;
            m_CreatedObjects.Add(go);
            return go;
        }

        static JsonElement ExecuteHierarchy(object arguments)
        {
            var req = JsonSerializer.SerializeToUtf8Bytes(new { tool = "scene_hierarchy", arguments });
            string raw = EditMcpBridge.Execute(req);
            using var doc = JsonDocument.Parse(raw);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), raw);
            return doc.RootElement.GetProperty("result").Clone();
        }

        static JsonElement ExecuteSceneFind(object arguments)
        {
            var req = JsonSerializer.SerializeToUtf8Bytes(new { tool = "scene_find", arguments });
            string raw = EditMcpBridge.Execute(req);
            using var doc = JsonDocument.Parse(raw);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), raw);
            return doc.RootElement.GetProperty("result").Clone();
        }

        sealed class DecodedBinaryNode
        {
            public int InstanceId;
            public string Name;
            public string Tag;
            public int Layer;
            public bool ActiveSelf;
            public bool ActiveInHierarchy;
            public bool IsStatic;
            public bool IsPrefabInstance;
            public string PrefabAssetPath;
            public List<(int InstanceId, string TypeName, byte EnabledState)> Components = new();
            public List<DecodedBinaryNode> Children = new();
        }

        static string ReadUtf8(BinaryReader r)
        {
            int len = (int)r.ReadUInt32();
            return len == 0 ? "" : Encoding.UTF8.GetString(r.ReadBytes(len));
        }

        static Dictionary<string, List<DecodedBinaryNode>> DecodeBinaryHierarchy(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicHierarchy, r.ReadUInt32());
            _ = r.ReadUInt64(); // sessionGeneration
            _ = r.ReadByte(); // headerFlags (scene visibility isolation/enabled)
            uint strCount = r.ReadUInt32();
            var strings = new string[strCount];
            for (uint i = 0; i < strCount; i++) strings[i] = ReadUtf8(r);

            uint sceneCount = r.ReadUInt32();
            var byScene = new Dictionary<string, List<DecodedBinaryNode>>(StringComparer.Ordinal);
            for (uint s = 0; s < sceneCount; s++)
            {
                string sName = ReadUtf8(r);
                string sPath = ReadUtf8(r);
                _ = r.ReadByte(); // flags
                uint rootCount = r.ReadUInt32();
                var roots = new List<DecodedBinaryNode>((int)rootCount);
                for (uint i = 0; i < rootCount; i++)
                    roots.Add(ReadBinaryNode(r, strings));
                byScene[string.IsNullOrEmpty(sPath) ? sName : sPath] = roots;
            }
            return byScene;
        }

        static DecodedBinaryNode ReadBinaryNode(BinaryReader r, string[] strings)
        {
            var node = new DecodedBinaryNode
            {
                InstanceId = r.ReadInt32(),
                Name = ReadUtf8(r),
                Tag = strings[r.ReadUInt32()],
                Layer = r.ReadInt32(),
            };
            byte flags = r.ReadByte();
            node.ActiveSelf = (flags & 1) != 0;
            node.ActiveInHierarchy = (flags & 2) != 0;
            node.IsStatic = (flags & 4) != 0;
            node.IsPrefabInstance = (flags & 8) != 0;
            _ = r.ReadByte(); // visFlags
            uint prefabIdx = r.ReadUInt32();
            node.PrefabAssetPath = prefabIdx == uint.MaxValue ? null : strings[prefabIdx];

            uint compCount = r.ReadUInt32();
            for (uint c = 0; c < compCount; c++)
            {
                int cid = r.ReadInt32();
                string typeName = strings[r.ReadUInt32()];
                byte enabled = r.ReadByte();
                node.Components.Add((cid, typeName, enabled));
            }
            uint childCount = r.ReadUInt32();
            for (uint i = 0; i < childCount; i++)
                node.Children.Add(ReadBinaryNode(r, strings));
            return node;
        }

        static Dictionary<string, JsonElement> IndexJsonByName(JsonElement roots)
        {
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            void Walk(JsonElement node)
            {
                map[node.GetProperty("name").GetString()] = node;
                foreach (var child in node.GetProperty("children").EnumerateArray())
                    Walk(child);
            }
            foreach (var r in roots.EnumerateArray()) Walk(r);
            return map;
        }

        static Dictionary<string, DecodedBinaryNode> IndexBinaryByName(List<DecodedBinaryNode> roots)
        {
            var map = new Dictionary<string, DecodedBinaryNode>(StringComparer.Ordinal);
            void Walk(DecodedBinaryNode node)
            {
                map[node.Name] = node;
                foreach (var child in node.Children) Walk(child);
            }
            foreach (var r in roots) Walk(r);
            return map;
        }

        [Fact]
        public void HierarchyAndReadHierarchy_MatchPrefabUtilityAcrossNestedVariantsOverridesAndDepthLimits()
        {
            string sceneGuid = "11111111111111111111111111111111";
            string innerGuid = "22222222222222222222222222222222";
            string outerGuid = "33333333333333333333333333333333";
            string baseGuid = "44444444444444444444444444444444";
            string variantGuid = "55555555555555555555555555555555";
            string missingGuid = "66666666666666666666666666666666";

            const string scenePath = "Assets/Scenes/HierarchyParity.unity";
            const string innerPath = "Assets/Prefabs/Inner.prefab";
            const string outerPath = "Assets/Prefabs/Outer.prefab";
            const string basePath = "Assets/Prefabs/Base.prefab";
            const string variantPath = "Assets/Prefabs/Variant.prefab";

            string listJson = JsonSerializer.Serialize(new[]
            {
                new { guid = sceneGuid, path = scenePath, kind = "scene" },
                new { guid = innerGuid, path = innerPath, kind = "prefab" },
                new { guid = outerGuid, path = outerPath, kind = "prefab" },
                new { guid = baseGuid, path = basePath, kind = "prefab" },
                new { guid = variantGuid, path = variantPath, kind = "prefab" },
            });

            AssetDatabaseRuntime.InfoOverride = g => g switch
            {
                var x when string.Equals(x, innerGuid, StringComparison.OrdinalIgnoreCase) => new AssetDatabaseRuntime.AssetInfo { Guid = innerGuid, Path = innerPath, Kind = "prefab" },
                var x when string.Equals(x, outerGuid, StringComparison.OrdinalIgnoreCase) => new AssetDatabaseRuntime.AssetInfo { Guid = outerGuid, Path = outerPath, Kind = "prefab" },
                var x when string.Equals(x, baseGuid, StringComparison.OrdinalIgnoreCase) => new AssetDatabaseRuntime.AssetInfo { Guid = baseGuid, Path = basePath, Kind = "prefab" },
                var x when string.Equals(x, variantGuid, StringComparison.OrdinalIgnoreCase) => new AssetDatabaseRuntime.AssetInfo { Guid = variantGuid, Path = variantPath, Kind = "prefab" },
                var x when string.Equals(x, sceneGuid, StringComparison.OrdinalIgnoreCase) => new AssetDatabaseRuntime.AssetInfo { Guid = sceneGuid, Path = scenePath, Kind = "scene" },
                _ => null,
            };

            using var listing = AssetDatabase.ListForTests(listJson);

            // 1. Inner.prefab (Regular): InnerRoot -> InnerLeaf
            var innerFile = new LoadedFile { Guid = innerGuid, Path = innerPath };
            using (ObjectRegistry.AsAssets())
            {
                var innerRoot = MakeAssetGo(innerFile, "InnerRoot", null, 100);
                MakeAssetGo(innerFile, "InnerLeaf", innerRoot.transform, 110);
                innerFile.MainObject = innerRoot;
                innerFile.Roots.Add(innerRoot);
            }
            AssetDatabaseRuntime.AddLoaded(innerFile);
            m_LoadedGuids.Add(innerGuid);

            // 2. Outer.prefab (Regular) containing nested Inner.prefab + AddedInOuter under nested InnerRoot
            var outerFile = new LoadedFile { Guid = outerGuid, Path = outerPath };
            using (ObjectRegistry.AsAssets())
            {
                var outerRoot = MakeAssetGo(outerFile, "OuterRoot", null, 200);
                var nestedInnerInst = new PrefabInstanceData { SourceGuid = innerGuid, InAsset = true };
                var nestedInnerRoot = MakeAssetGo(outerFile, "NestedInner", outerRoot.transform, 210);
                var nestedInnerLeaf = MakeAssetGo(outerFile, "NestedInnerLeaf", nestedInnerRoot.transform, 220);
                PrefabLinks.Set(nestedInnerRoot, new PrefabLink { SourceGuid = innerGuid, SourceFileId = 100, Instance = nestedInnerInst });
                PrefabLinks.Set(nestedInnerLeaf, new PrefabLink { SourceGuid = innerGuid, SourceFileId = 110, Instance = nestedInnerInst });
                // Added inside Outer.prefab under NestedInner: belongs to Outer.prefab, NOT Inner.prefab!
                MakeAssetGo(outerFile, "AddedInOuter", nestedInnerRoot.transform, 230);
                outerFile.MainObject = outerRoot;
                outerFile.Roots.Add(outerRoot);
            }
            AssetDatabaseRuntime.AddLoaded(outerFile);
            m_LoadedGuids.Add(outerGuid);

            // 3. Base.prefab (Regular) and Variant.prefab (Variant of Base.prefab)
            var baseFile = new LoadedFile { Guid = baseGuid, Path = basePath };
            using (ObjectRegistry.AsAssets())
            {
                var baseRoot = MakeAssetGo(baseFile, "BaseRoot", null, 300);
                MakeAssetGo(baseFile, "BaseChild", baseRoot.transform, 310);
                baseFile.MainObject = baseRoot;
                baseFile.Roots.Add(baseRoot);
            }
            AssetDatabaseRuntime.AddLoaded(baseFile);
            m_LoadedGuids.Add(baseGuid);

            var variantFile = new LoadedFile { Guid = variantGuid, Path = variantPath };
            using (ObjectRegistry.AsAssets())
            {
                var varInst = new PrefabInstanceData { SourceGuid = baseGuid, InAsset = true };
                var varRoot = MakeAssetGo(variantFile, "VariantRoot", null, 400);
                var varBaseChild = MakeAssetGo(variantFile, "VariantBaseChild", varRoot.transform, 410);
                PrefabLinks.Set(varRoot, new PrefabLink { SourceGuid = baseGuid, SourceFileId = 300, Instance = varInst });
                PrefabLinks.Set(varBaseChild, new PrefabLink { SourceGuid = baseGuid, SourceFileId = 310, Instance = varInst });
                MakeAssetGo(variantFile, "VariantAddedChild", varRoot.transform, 420);
                variantFile.MainObject = varRoot;
                variantFile.Roots.Add(varRoot);
            }
            AssetDatabaseRuntime.AddLoaded(variantFile);
            m_LoadedGuids.Add(variantGuid);

            // Build scene hierarchy with all cases:
            var scene = CreateLoadedScene("HierarchyParity", scenePath);

            // Scene instance of Outer.prefab
            var outerSceneInst = new PrefabInstanceData { SourceGuid = outerGuid };
            var goOuter = MakeSceneGo(scene, "OuterInst", null, 1000);
            var goNested = MakeSceneGo(scene, "NestedInner", goOuter.transform, 1010);
            var goNestedLeaf = MakeSceneGo(scene, "NestedInnerLeaf", goNested.transform, 1020);
            var goAddedInOuter = MakeSceneGo(scene, "AddedInOuter", goNested.transform, 1030);
            PrefabLinks.Set(goOuter, new PrefabLink { SourceGuid = outerGuid, SourceFileId = 200, Instance = outerSceneInst });
            PrefabLinks.Set(goNested, new PrefabLink { SourceGuid = outerGuid, SourceFileId = 210, Instance = outerSceneInst });
            PrefabLinks.Set(goNestedLeaf, new PrefabLink { SourceGuid = outerGuid, SourceFileId = 220, Instance = outerSceneInst });
            PrefabLinks.Set(goAddedInOuter, new PrefabLink { SourceGuid = outerGuid, SourceFileId = 230, Instance = outerSceneInst });

            // Added GameObject override under OuterInst (plain GO, not linked), with a nested Inner instance underneath!
            var goAddedOverride = MakeSceneGo(scene, "AddedOverride", goOuter.transform, 1040);
            goAddedOverride.SetActive(false); // Inactive ancestor control for activeInHierarchy!
            var innerUnderAddedInst = new PrefabInstanceData { SourceGuid = innerGuid };
            var goInnerUnderAdded = MakeSceneGo(scene, "InnerUnderAdded", goAddedOverride.transform, 1050);
            var goInnerUnderAddedLeaf = MakeSceneGo(scene, "InnerUnderAddedLeaf", goInnerUnderAdded.transform, 1060);
            PrefabLinks.Set(goInnerUnderAdded, new PrefabLink { SourceGuid = innerGuid, SourceFileId = 100, Instance = innerUnderAddedInst });
            PrefabLinks.Set(goInnerUnderAddedLeaf, new PrefabLink { SourceGuid = innerGuid, SourceFileId = 110, Instance = innerUnderAddedInst });

            // Scene instance of Variant.prefab + a component with GlobalObjectId
            var varSceneInst = new PrefabInstanceData { SourceGuid = variantGuid };
            var goVar = MakeSceneGo(scene, "VariantInst", null, 2000);
            var varRenderer = goVar.AddComponent<MeshRenderer>();
            varRenderer.enabled = false;
            scene.FileIds[varRenderer] = 2002;
            var goVarBaseChild = MakeSceneGo(scene, "VariantBaseChild", goVar.transform, 2010);
            var goVarAddedChild = MakeSceneGo(scene, "VariantAddedChild", goVar.transform, 2020);
            PrefabLinks.Set(goVar, new PrefabLink { SourceGuid = variantGuid, SourceFileId = 400, Instance = varSceneInst });
            PrefabLinks.Set(goVarBaseChild, new PrefabLink { SourceGuid = variantGuid, SourceFileId = 410, Instance = varSceneInst });
            PrefabLinks.Set(goVarAddedChild, new PrefabLink { SourceGuid = variantGuid, SourceFileId = 420, Instance = varSceneInst });

            // Missing prefab instance
            var missingInst = new PrefabInstanceData { SourceGuid = missingGuid, SourceMissing = true };
            var goMissingRoot = MakeSceneGo(scene, "MissingRoot", null, 3000);
            var goMissingChild = MakeSceneGo(scene, "MissingChild", goMissingRoot.transform, 3010);
            PrefabLinks.Set(goMissingRoot, new PrefabLink { SourceGuid = missingGuid, SourceFileId = 500, Instance = missingInst });
            PrefabLinks.Set(goMissingChild, new PrefabLink { SourceGuid = missingGuid, SourceFileId = 510, Instance = missingInst });

            // 1. Verify full-depth MCP scene_hierarchy matches public PrefabUtility & GlobalObjectId on every single node!
            var fullRes = ExecuteHierarchy(new { scene = scenePath });
            var rootsJson = fullRes.GetProperty("scenes")[0].GetProperty("roots");
            var byName = IndexJsonByName(rootsJson);

            var allTestGos = new[]
            {
                goOuter, goNested, goNestedLeaf, goAddedInOuter,
                goAddedOverride, goInnerUnderAdded, goInnerUnderAddedLeaf,
                goVar, goVarBaseChild, goVarAddedChild,
                goMissingRoot, goMissingChild,
            };

            foreach (var go in allTestGos)
            {
                Assert.True(byName.TryGetValue(go.name, out var node), $"Missing node {go.name}");
                bool expectedInst = PrefabUtility.IsPartOfPrefabInstance(go);
                bool expectedRoot = PrefabUtility.IsAnyPrefabInstanceRoot(go);
                string expectedPath = expectedInst ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go) : null;
                var expectedGid = GlobalObjectId.GetGlobalObjectIdSlow(go);
                string expectedGidStr = expectedGid.identifierType == 0 ? null : expectedGid.ToString();

                Assert.Equal(go.GetInstanceID(), node.GetProperty("instanceId").GetInt32());
                Assert.Equal(expectedGidStr, node.GetProperty("globalObjectId").GetString());
                Assert.Equal(go.activeSelf, node.GetProperty("activeSelf").GetBoolean());
                Assert.Equal(go.activeInHierarchy, node.GetProperty("activeInHierarchy").GetBoolean());
                Assert.Equal(go.transform.GetSiblingIndex(), node.GetProperty("siblingIndex").GetInt32());
                Assert.Equal(EditMcpBridge.HierarchyPath(go.transform), node.GetProperty("path").GetString());

                var pf = node.GetProperty("prefab");
                Assert.Equal(expectedInst, pf.GetProperty("isPrefabInstance").GetBoolean());
                Assert.Equal(expectedRoot, pf.GetProperty("isPrefabRoot").GetBoolean());
                Assert.Equal(expectedPath, pf.GetProperty("prefabAssetPath").GetString());
            }

            // Explicit semantic assertions for tricky controls:
            // AddedInOuter is under NestedInner (Inner.prefab), yet belongs to Outer.prefab!
            Assert.Equal(innerPath, byName["NestedInner"].GetProperty("prefab").GetProperty("prefabAssetPath").GetString());
            Assert.Equal(innerPath, byName["NestedInnerLeaf"].GetProperty("prefab").GetProperty("prefabAssetPath").GetString());
            Assert.Equal(outerPath, byName["AddedInOuter"].GetProperty("prefab").GetProperty("prefabAssetPath").GetString());
            Assert.False(byName["AddedInOuter"].GetProperty("prefab").GetProperty("isPrefabRoot").GetBoolean());
            // Variant root & children all report Variant.prefab (not Base.prefab)!
            Assert.Equal(variantPath, byName["VariantInst"].GetProperty("prefab").GetProperty("prefabAssetPath").GetString());
            Assert.Equal(variantPath, byName["VariantBaseChild"].GetProperty("prefab").GetProperty("prefabAssetPath").GetString());
            Assert.Equal(variantPath, byName["VariantAddedChild"].GetProperty("prefab").GetProperty("prefabAssetPath").GetString());
            // Added GameObject override is NOT a prefab instance; nested prefab under it IS, with inactive ancestor!
            Assert.False(byName["AddedOverride"].GetProperty("prefab").GetProperty("isPrefabInstance").GetBoolean());
            Assert.Null(byName["AddedOverride"].GetProperty("prefab").GetProperty("prefabAssetPath").GetString());
            Assert.True(byName["InnerUnderAdded"].GetProperty("prefab").GetProperty("isPrefabInstance").GetBoolean());
            Assert.True(byName["InnerUnderAdded"].GetProperty("prefab").GetProperty("isPrefabRoot").GetBoolean());
            Assert.Equal(innerPath, byName["InnerUnderAdded"].GetProperty("prefab").GetProperty("prefabAssetPath").GetString());
            Assert.True(byName["InnerUnderAdded"].GetProperty("activeSelf").GetBoolean());
            Assert.False(byName["InnerUnderAdded"].GetProperty("activeInHierarchy").GetBoolean());
            // Missing prefab instance root vs child
            Assert.True(byName["MissingRoot"].GetProperty("prefab").GetProperty("isPrefabInstance").GetBoolean());
            Assert.True(byName["MissingRoot"].GetProperty("prefab").GetProperty("isPrefabRoot").GetBoolean());
            Assert.False(byName["MissingChild"].GetProperty("prefab").GetProperty("isPrefabRoot").GetBoolean());
            // Component GlobalObjectId + enabled state on VariantInst's disabled MeshRenderer
            var varComps = byName["VariantInst"].GetProperty("components");
            Assert.Equal(2, varComps.GetArrayLength());
            Assert.Equal("MeshRenderer", varComps[1].GetProperty("shortType").GetString());
            Assert.False(varComps[1].GetProperty("enabled").GetBoolean());
            Assert.Equal(GlobalObjectId.GetGlobalObjectIdSlow(varRenderer).ToString(), varComps[1].GetProperty("globalObjectId").GetString());

            // 2. Verify maxDepth=1 and includeComponents=false pruning
            var d1NoComp = ExecuteHierarchy(new { scene = scenePath, maxDepth = 1, includeComponents = false });
            var d1Map = IndexJsonByName(d1NoComp.GetProperty("scenes")[0].GetProperty("roots"));
            Assert.Contains("OuterInst", d1Map.Keys);
            Assert.Contains("NestedInner", d1Map.Keys);
            Assert.DoesNotContain("NestedInnerLeaf", d1Map.Keys);
            Assert.DoesNotContain("AddedInOuter", d1Map.Keys);
            Assert.Equal(0, d1Map["NestedInner"].GetProperty("children").GetArrayLength());
            Assert.False(d1Map["OuterInst"].TryGetProperty("components", out _));

            // 3. Verify rootId subtree query preserves full ancestor path & inactive ancestor state
            string subHandle = EditMcpBridge.MakeHandle(goInnerUnderAdded);
            var subRes = ExecuteHierarchy(new { rootId = subHandle, maxDepth = 1 });
            var subRoot = subRes.GetProperty("root");
            Assert.Equal("OuterInst/AddedOverride/InnerUnderAdded", subRoot.GetProperty("path").GetString());
            Assert.True(subRoot.GetProperty("activeSelf").GetBoolean());
            Assert.False(subRoot.GetProperty("activeInHierarchy").GetBoolean());
            Assert.Equal(1, subRoot.GetProperty("children").GetArrayLength());
            Assert.Equal("OuterInst/AddedOverride/InnerUnderAdded/InnerUnderAddedLeaf",
                subRoot.GetProperty("children")[0].GetProperty("path").GetString());

            // 4. Verify EditorGuiNativeBridge.ReadHierarchy binary UBH1 matches exact same semantics (including AddedInOuter!)
            var binScenes = DecodeBinaryHierarchy(EditorGuiNativeBridge.ReadHierarchyBytesForTests());
            Assert.True(binScenes.TryGetValue(scenePath, out var binRoots));
            var binByName = IndexBinaryByName(binRoots);
            foreach (var go in allTestGos)
            {
                Assert.True(binByName.TryGetValue(go.name, out var bNode), $"Missing binary node {go.name}");
                bool expectedInst = PrefabUtility.IsPartOfPrefabInstance(go);
                string rawPath = expectedInst ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go) : null;
                string expectedBinPath = string.IsNullOrEmpty(rawPath) ? null : rawPath;
                Assert.Equal(go.GetInstanceID(), bNode.InstanceId);
                Assert.Equal(go.activeSelf, bNode.ActiveSelf);
                Assert.Equal(go.activeInHierarchy, bNode.ActiveInHierarchy);
                Assert.Equal(expectedInst, bNode.IsPrefabInstance);
                Assert.Equal(expectedBinPath, bNode.PrefabAssetPath);
            }
            Assert.Equal(outerPath, binByName["AddedInOuter"].PrefabAssetPath);
            Assert.Equal(innerPath, binByName["NestedInnerLeaf"].PrefabAssetPath);

            // 5. Verify scene_find with prefabAssetPath & path filter matches exact expected sets
            var findOuter = ExecuteSceneFind(new { scene = scenePath, prefabAssetPath = outerPath });
            Assert.Equal(2, findOuter.GetProperty("total").GetInt32()); // OuterInst + AddedInOuter
            var findInner = ExecuteSceneFind(new { scene = scenePath, prefabAssetPath = innerPath });
            Assert.Equal(4, findInner.GetProperty("total").GetInt32()); // NestedInner, NestedInnerLeaf, InnerUnderAdded, InnerUnderAddedLeaf
            var findByPath = ExecuteSceneFind(new { scene = scenePath, path = "AddedOverride/InnerUnderAdded" });
            Assert.Equal(1, findByPath.GetProperty("total").GetInt32());
        }

        [Fact]
        public void AssetDatabaseRuntime_TryGetLocation_HandlesReassignIdAliasesAndNulls()
        {
            const string guidA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string guidB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

            Assert.False(AssetDatabaseRuntime.TryGetLocation(null, out _, out _));

            var matA = new Texture2D(1, 1);
            var matB = new Texture2D(1, 1);
            m_CreatedObjects.Add(matA);
            m_CreatedObjects.Add(matB);

            try
            {
                // Add & lookup
                AssetDatabaseRuntime.SetCachedObjectForTests(guidA, 1001, matA);
                Assert.True(AssetDatabaseRuntime.TryGetLocation(matA, out var g1, out var f1));
                Assert.Equal(guidA, g1);
                Assert.Equal(1001, f1);
                Assert.False(AssetDatabaseRuntime.TryGetLocation(matB, out _, out _));

                // ReassignId moves the reverse index cleanly
                int reassignedId = -987654321;
                ObjectRegistry.ReassignId(matA, reassignedId);
                Assert.True(AssetDatabaseRuntime.TryGetLocation(matA, out var g2, out var f2));
                Assert.Equal(guidA, g2);
                Assert.Equal(1001, f2);

                // Secondary fileId alias sharing the same instance ID (collision list)
                AssetDatabaseRuntime.SetCachedObjectForTests(guidB, 2002, matA);
                Assert.True(AssetDatabaseRuntime.TryGetLocation(matA, out var g3, out var f3));
                Assert.Equal(guidA, g3);
                Assert.Equal(1001, f3);

                // Removing primary key promotes secondary alias cleanly
                AssetDatabaseRuntime.SetCachedObjectForTests(guidA, 1001, null);
                Assert.True(AssetDatabaseRuntime.TryGetLocation(matA, out var g4, out var f4));
                Assert.Equal(guidB, g4);
                Assert.Equal(2002, f4);

                // Removing last key clears reverse lookup
                AssetDatabaseRuntime.SetCachedObjectForTests(guidB, 2002, null);
                Assert.False(AssetDatabaseRuntime.TryGetLocation(matA, out _, out _));
            }
            finally
            {
                AssetDatabaseRuntime.SetCachedObjectForTests(guidA, 1001, null);
                AssetDatabaseRuntime.SetCachedObjectForTests(guidB, 2002, null);
            }
        }

        [Fact]
        public void GlobalObjectId_SceneGuidCacheInvalidatesWhenAssetListingChanges()
        {
            const string scenePath = "Assets/Scenes/CacheControl.unity";
            const string guid1 = "12121212121212121212121212121212";
            const string guid2 = "34343434343434343434343434343434";

            var scene = CreateLoadedScene("CacheControl", scenePath);
            var go = MakeSceneGo(scene, "Target", null, 7777);

            using (AssetDatabase.ListForTests(JsonSerializer.Serialize(new[] { new { guid = guid1, path = scenePath, kind = "scene" } })))
            {
                var id1 = GlobalObjectId.GetGlobalObjectIdSlow(go);
                Assert.Equal($"GlobalObjectId_V1-2-{guid1}-7777-0", id1.ToString());

                // Nested listing replaces the scene's GUID -> cache must invalidate immediately.
                using (AssetDatabase.ListForTests(JsonSerializer.Serialize(new[] { new { guid = guid2, path = scenePath, kind = "scene" } })))
                {
                    var id2 = GlobalObjectId.GetGlobalObjectIdSlow(go);
                    Assert.Equal($"GlobalObjectId_V1-2-{guid2}-7777-0", id2.ToString());
                }

                // Restoring outer listing must also invalidate back to guid1.
                var id3 = GlobalObjectId.GetGlobalObjectIdSlow(go);
                Assert.Equal($"GlobalObjectId_V1-2-{guid1}-7777-0", id3.ToString());
            }
        }

        [Fact]
        public void SceneHierarchy_RootIdInDontDestroyOnLoadAndNullSourceGuidMatchPublicApis()
        {
            const string sceneGuid = "51515151515151515151515151515151";
            const string prefabGuid = "52525252525252525252525252525252";
            const string scenePath = "Assets/Scenes/DdolRootId.unity";
            const string prefabPath = "Assets/Prefabs/ValidSource.prefab";

            string listJson = JsonSerializer.Serialize(new[]
            {
                new { guid = sceneGuid, path = scenePath, kind = "scene" },
                new { guid = prefabGuid, path = prefabPath, kind = "prefab" },
            });
            AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, prefabGuid, StringComparison.OrdinalIgnoreCase)
                ? new AssetDatabaseRuntime.AssetInfo { Guid = prefabGuid, Path = prefabPath, Kind = "prefab" }
                : string.Equals(g, sceneGuid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo { Guid = sceneGuid, Path = scenePath, Kind = "scene" }
                    : null;

            using var listing = AssetDatabase.ListForTests(listJson);

            var prefabFile = new LoadedFile { Guid = prefabGuid, Path = prefabPath };
            using (ObjectRegistry.AsAssets())
            {
                var pRoot = MakeAssetGo(prefabFile, "ValidSourceRoot", null, 100);
                MakeAssetGo(prefabFile, "ValidSourceChild", pRoot.transform, 110);
                prefabFile.MainObject = pRoot;
                prefabFile.Roots.Add(pRoot);
            }
            AssetDatabaseRuntime.AddLoaded(prefabFile);
            m_LoadedGuids.Add(prefabGuid);

            // Ensure SceneRegistry.Loaded has exactly 1 scene so we exercise the single-scene fast path.
            var prevLoaded = new List<SceneData>(SceneRegistry.Loaded);
            SceneRegistry.Loaded.Clear();
            var ddolGo = new GameObject("MovedToDdol");
            m_CreatedGos.Add(ddolGo);
            try
            {
                var scene = CreateLoadedScene("DdolRootId", scenePath);
                Assert.Single(SceneRegistry.Loaded);

                // Register ddolGo's fileId in the loaded scene, then move its m_Scene to DontDestroyOnLoad.
                scene.FileIds[ddolGo] = 9001;
                scene.FileIds[ddolGo.m_Transform] = 9002;
                SceneRegistry.Get(ddolGo.m_Scene)?.Roots.Remove(ddolGo);
                var ddolScene = SceneRegistry.DontDestroyOnLoad;
                ddolGo.m_Scene = ddolScene.Handle;
                ddolScene.Roots.Add(ddolGo);

                // Control 1 (P1): rootId query for an object whose m_Scene is DontDestroyOnLoad must still
                // resolve its GlobalObjectId from SceneRegistry.Loaded[0].FileIds (not return null).
                var expectedGid = GlobalObjectId.GetGlobalObjectIdSlow(ddolGo);
                Assert.Equal($"GlobalObjectId_V1-2-{sceneGuid}-9001-0", expectedGid.ToString());
                var ddolRes = ExecuteHierarchy(new { rootId = EditMcpBridge.MakeHandle(ddolGo), maxDepth = 0 });
                Assert.Equal(expectedGid.ToString(), ddolRes.GetProperty("root").GetProperty("globalObjectId").GetString());

                // Control 2 (P2): PrefabLink with non-missing Instance (SourceGuid set) but link.SourceGuid == null
                // must match PrefabUtility.IsAnyPrefabInstanceRoot == false (not missing-prefab root == true).
                var nonMissingInst = new PrefabInstanceData { SourceGuid = prefabGuid, SourceMissing = false };
                var nullLinkGo = MakeSceneGo(scene, "NullSourceLinkGo", null, 9010);
                PrefabLinks.Set(nullLinkGo, new PrefabLink { SourceGuid = null, SourceFileId = 100, Instance = nonMissingInst });
                Assert.False(PrefabUtility.IsAnyPrefabInstanceRoot(nullLinkGo));

                var nullLinkRes = ExecuteHierarchy(new { scene = scenePath, maxDepth = 1 });
                var map = IndexJsonByName(nullLinkRes.GetProperty("scenes")[0].GetProperty("roots"));
                Assert.True(map["NullSourceLinkGo"].GetProperty("prefab").GetProperty("isPrefabInstance").GetBoolean());
                Assert.False(map["NullSourceLinkGo"].GetProperty("prefab").GetProperty("isPrefabRoot").GetBoolean());

                // Control 3 (P2): Instance with Instance.SourceGuid == null and two links (one existing child -> false,
                // one missing -> true) must evaluate Missing(link) per link rather than memoizing solely by PrefabInstanceData.
                var sharedNullInst = new PrefabInstanceData { SourceGuid = null, SourceMissing = false };
                var validLinkGo = MakeSceneGo(scene, "SharedNullInstValid", null, 9020);
                var missingLinkGo = MakeSceneGo(scene, "SharedNullInstMissing", null, 9030);
                PrefabLinks.Set(validLinkGo, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 110, Instance = sharedNullInst });
                PrefabLinks.Set(missingLinkGo, new PrefabLink { SourceGuid = "99999999999999999999999999999999", SourceFileId = 100, Instance = sharedNullInst });

                var mixedRes = ExecuteHierarchy(new { scene = scenePath, maxDepth = 1 });
                var mixedMap = IndexJsonByName(mixedRes.GetProperty("scenes")[0].GetProperty("roots"));
                Assert.False(PrefabUtility.IsAnyPrefabInstanceRoot(validLinkGo));
                Assert.True(PrefabUtility.IsAnyPrefabInstanceRoot(missingLinkGo));
                Assert.False(mixedMap["SharedNullInstValid"].GetProperty("prefab").GetProperty("isPrefabRoot").GetBoolean());
                Assert.True(mixedMap["SharedNullInstMissing"].GetProperty("prefab").GetProperty("isPrefabRoot").GetBoolean());
            }
            finally
            {
                SceneRegistry.ExistingDontDestroyOnLoad?.Roots.Remove(ddolGo);
                SceneRegistry.Loaded.Clear();
                SceneRegistry.Loaded.AddRange(prevLoaded);
            }
        }

        [Fact]
        public void LargeHierarchy_10000Nodes_MaxDepthAndFullReadHierarchyScaleCleanly()
        {
            const string sceneGuid = "77777777777777777777777777777777";
            const string prefabGuid = "88888888888888888888888888888888";
            const string scenePath = "Assets/Scenes/LargeScale10k.unity";
            const string prefabPath = "Assets/Prefabs/Prop10k.prefab";

            string listJson = JsonSerializer.Serialize(new[]
            {
                new { guid = sceneGuid, path = scenePath, kind = "scene" },
                new { guid = prefabGuid, path = prefabPath, kind = "prefab" },
            });
            AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, prefabGuid, StringComparison.OrdinalIgnoreCase)
                ? new AssetDatabaseRuntime.AssetInfo { Guid = prefabGuid, Path = prefabPath, Kind = "prefab" }
                : new AssetDatabaseRuntime.AssetInfo { Guid = sceneGuid, Path = scenePath, Kind = "scene" };

            using var listing = AssetDatabase.ListForTests(listJson);

            var prefabFile = new LoadedFile { Guid = prefabGuid, Path = prefabPath };
            using (ObjectRegistry.AsAssets())
            {
                var pRoot = MakeAssetGo(prefabFile, "PropRoot", null, 10);
                MakeAssetGo(prefabFile, "PropMesh", pRoot.transform, 20);
                prefabFile.MainObject = pRoot;
                prefabFile.Roots.Add(pRoot);
            }
            AssetDatabaseRuntime.AddLoaded(prefabFile);
            m_LoadedGuids.Add(prefabGuid);

            // Populate 3,000 cached asset entries in AssetDatabaseRuntime to exercise O(1) TryGetLocation
            // under realistic asset-cache pressure (would take seconds under linear scan).
            var fillerAssets = new List<(string Guid, long FileId, Object Obj)>(3000);
            try
            {
                using (ObjectRegistry.AsAssets())
                {
                    for (int i = 0; i < 3000; i++)
                    {
                        var filler = new Texture2D(1, 1);
                        filler.IsPersistentAsset = true;
                        string fg = $"999999999999999999999999{i:x8}";
                        AssetDatabaseRuntime.SetCachedObjectForTests(fg, 2800000, filler);
                        fillerAssets.Add((fg, 2800000, filler));
                        m_CreatedObjects.Add(filler);
                    }
                }

                // Build a 10,000-node hierarchy:
                // Depth 0: 10 roots
                // Depth 1: 10 * 10 = 100 groups
                // Depth 2: 100 * 49 = 4,900 prefab roots (total at depth <= 2: 5,010)
                // Depth 3: 4,900 * 1 = 4,900 prefab children + 90 extra children = 10,000 total GOs!
                var scene = CreateLoadedScene("LargeScale10k", scenePath);
                long nextFid = 100000;
                int totalCreated = 0;
                for (int r = 0; r < 10; r++)
                {
                    var root = MakeSceneGo(scene, $"Sector_{r}", null, nextFid);
                    nextFid += 2;
                    totalCreated++;
                    for (int g = 0; g < 10; g++)
                    {
                        var group = MakeSceneGo(scene, $"Group_{r}_{g}", root.transform, nextFid);
                        nextFid += 2;
                        totalCreated++;
                        int propsInGroup = (r == 9 && g == 9) ? 94 : 49; // 99*49 + 94 = 4945 pairs -> 9890 + 110 = 10000
                        for (int p = 0; p < propsInGroup; p++)
                        {
                            var inst = new PrefabInstanceData { SourceGuid = prefabGuid };
                            var propRoot = MakeSceneGo(scene, $"Prop_{r}_{g}_{p}", group.transform, nextFid);
                            nextFid += 2;
                            var propChild = MakeSceneGo(scene, $"Mesh_{r}_{g}_{p}", propRoot.transform, nextFid);
                            nextFid += 2;
                            PrefabLinks.Set(propRoot, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 10, Instance = inst });
                            PrefabLinks.Set(propChild, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 20, Instance = inst });
                            totalCreated += 2;
                        }
                    }
                }
                Assert.Equal(10000, totalCreated);

                // 1. scene_hierarchy(maxDepth=2) must prune depth 3 (returning 10 + 100 + 4945 = 5055 nodes) and run quickly
                var swD2 = Stopwatch.StartNew();
                var d2Res = ExecuteHierarchy(new { scene = scenePath, maxDepth = 2 });
                swD2.Stop();

                int d2Count = 0;
                int d2PrefabRoots = 0;
                void CountJson(JsonElement n)
                {
                    d2Count++;
                    var pf = n.GetProperty("prefab");
                    if (pf.GetProperty("isPrefabRoot").GetBoolean())
                    {
                        d2PrefabRoots++;
                        Assert.Equal(prefabPath, pf.GetProperty("prefabAssetPath").GetString());
                    }
                    foreach (var c in n.GetProperty("children").EnumerateArray()) CountJson(c);
                }
                foreach (var r in d2Res.GetProperty("scenes")[0].GetProperty("roots").EnumerateArray())
                    CountJson(r);

                Assert.Equal(5055, d2Count);
                Assert.Equal(4945, d2PrefabRoots);
                Assert.True(swD2.ElapsedMilliseconds < 2000, $"scene_hierarchy(maxDepth=2) on 10k tree took {swD2.ElapsedMilliseconds}ms");

                // 2. Full-depth binary ReadHierarchy must decode all 10,000 nodes cleanly and rapidly
                var swBin = Stopwatch.StartNew();
                var binBytes = EditorGuiNativeBridge.ReadHierarchyBytesForTests();
                swBin.Stop();

                var binScenes = DecodeBinaryHierarchy(binBytes);
                Assert.True(binScenes.TryGetValue(scenePath, out var binRoots));
                int binTotal = 0;
                int binPrefabNodes = 0;
                void CountBin(DecodedBinaryNode n)
                {
                    binTotal++;
                    if (n.IsPrefabInstance)
                    {
                        binPrefabNodes++;
                        Assert.Equal(prefabPath, n.PrefabAssetPath);
                    }
                    foreach (var c in n.Children) CountBin(c);
                }
                foreach (var r in binRoots) CountBin(r);

                Assert.Equal(10000, binTotal);
                Assert.Equal(9890, binPrefabNodes);
                Assert.True(swBin.ElapsedMilliseconds < 1000, $"ReadHierarchy on 10k tree took {swBin.ElapsedMilliseconds}ms");
            }
            finally
            {
                for (int i = 0; i < fillerAssets.Count; i++)
                    AssetDatabaseRuntime.SetCachedObjectForTests(fillerAssets[i].Guid, fillerAssets[i].FileId, null);
            }
        }
    }
}
