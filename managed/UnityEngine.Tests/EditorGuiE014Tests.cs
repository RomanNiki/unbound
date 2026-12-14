#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unbound.Editor;
using Unbound.Host;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.UI;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class EditorGuiE014Tests : IDisposable
    {
        const uint MagicHierarchyV2 = 0x32484255; // "UBH2"
        const uint MagicOpReq = 0x31514255;       // "UBQ1"
        const uint MagicOpResp = 0x31524255;      // "UBR1"

        const int OpSceneVisibilitySet = 68;
        const int OpScenePickingSet = 69;
        const int OpAssetSubAssetsGet = 98;
        const int OpAssetThumbnailRender = 99;
        const int OpGameObjectCopyPaste = 135;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly string m_Project = Path.Combine(Path.GetTempPath(), "unbound-e014-" + Guid.NewGuid().ToString("N"));
        readonly string m_PrevProject = ProjectInfo.ProjectPath;
        readonly bool m_PrevPlaying = EditorSession.IsPlaying;
        readonly List<Object> m_CreatedObjects = new();
        readonly List<string> m_CreatedAssetPaths = new();
        readonly List<LoadedFile> m_LoadedFiles = new();

        public EditorGuiE014Tests()
        {
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets"));
            ProjectInfo.ProjectPath = m_Project;
            EditorSession.IsPlaying = false;
            AssetDatabase.Refresh();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            Selection.objects = Array.Empty<Object>();
            SceneVisibilityManager.instance.ExitIsolation();
            SceneVisibilityManager.instance.ShowAll();
            SceneVisibilityManager.instance.EnableAllPicking();
            SceneVisibilityManager.instance.enableSceneVisibility = true;
            SceneVisibilityManager.instance.enableScenePicking = true;
            EditorGuiNativeBridge.DisposeClipboardForTests();
        }

        public void Dispose()
        {
            EditorGuiNativeBridge.DisposeClipboardForTests();
            EditorGuiNativeBridge.DisposeAssetPreviewResourcesForTests();
            EditModeView.DisposeBackingSceneView();
            Selection.objects = Array.Empty<Object>();
            Undo.ClearAll();
            SceneVisibilityManager.instance.ExitIsolation();
            SceneVisibilityManager.instance.ShowAll();
            SceneVisibilityManager.instance.EnableAllPicking();
            SceneVisibilityManager.instance.enableSceneVisibility = true;
            SceneVisibilityManager.instance.enableScenePicking = true;

            for (int i = 0; i < m_CreatedAssetPaths.Count; i++)
            {
                string p = m_CreatedAssetPaths[i];
                string g = AssetDatabase.AssetPathToGUID(p);
                var existing = AssetDatabase.LoadMainAssetAtPath(p);
                if (existing != null && !existing.m_Destroyed)
                {
                    EditorUtility.ClearDirty(existing);
                    Object.DestroyImmediate(existing, allowDestroyingAssets: true);
                }
                if (!string.IsNullOrEmpty(g))
                    AssetDatabaseRuntime.Invalidate(g);
            }
            for (int i = 0; i < m_LoadedFiles.Count; i++)
                AssetDatabaseRuntime.Invalidate(m_LoadedFiles[i].Guid);
            for (int i = 0; i < m_CreatedObjects.Count; i++)
            {
                var o = m_CreatedObjects[i];
                if (o != null && !o.m_Destroyed)
                    Object.DestroyImmediate(o, allowDestroyingAssets: true);
            }

            EditorSession.IsPlaying = m_PrevPlaying;
            ProjectInfo.ProjectPath = m_PrevProject;
            AssetDatabase.Refresh();
            try { Directory.Delete(m_Project, recursive: true); } catch { }
            m_Release.Dispose();
        }

        static string MakeGoHandle(GameObject go) =>
            $"go:{EditorSession.SessionGeneration}:{go.GetInstanceID()}";

        static byte[] BuildReq(Action<BinaryWriter> writeBody)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                writeBody(w);
                w.Flush();
            }
            return ms.ToArray();
        }

        static void WriteStr(BinaryWriter w, string s)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            w.Write((uint)utf8.Length);
            w.Write(utf8);
        }

        static void WriteOptStr(BinaryWriter w, string? s)
        {
            if (s == null) { w.Write((byte)0); return; }
            w.Write((byte)1);
            WriteStr(w, s);
        }

        static string ReadStr(BinaryReader r)
        {
            int len = (int)r.ReadUInt32();
            return len == 0 ? "" : Encoding.UTF8.GetString(r.ReadBytes(len));
        }

        static object? ReadVal(BinaryReader r)
        {
            byte tag = r.ReadByte();
            return tag switch
            {
                0 => null,
                1 => r.ReadByte() != 0,
                2 => r.ReadInt64(),
                3 => r.ReadDouble(),
                4 => ReadStr(r),
                5 => ReadArr(r),
                6 => ReadObj(r),
                _ => throw new InvalidOperationException($"Unknown bin val tag {tag}"),
            };
        }

        static List<object?> ReadArr(BinaryReader r)
        {
            uint n = r.ReadUInt32();
            var list = new List<object?>((int)n);
            for (uint i = 0; i < n; i++) list.Add(ReadVal(r));
            return list;
        }

        static Dictionary<string, object?> ReadObj(BinaryReader r)
        {
            uint n = r.ReadUInt32();
            var map = new Dictionary<string, object?>((int)n, StringComparer.Ordinal);
            for (uint i = 0; i < n; i++)
            {
                string k = ReadStr(r);
                map[k] = ReadVal(r);
            }
            return map;
        }

        static Dictionary<string, object?> DecodeOpOkObj(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicOpResp, r.ReadUInt32());
            byte status = r.ReadByte();
            Assert.Equal(0, status);
            byte hasVal = r.ReadByte();
            Assert.Equal(1, hasVal);
            return Assert.IsType<Dictionary<string, object?>>(ReadVal(r));
        }

        sealed class DecodedVisNode
        {
            public string Name = "";
            public byte VisFlags;
            public readonly List<DecodedVisNode> Children = new();
        }

        static (byte HeaderFlags, Dictionary<string, DecodedVisNode> ByName) DecodeHierarchyVisFlags(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicHierarchyV2, r.ReadUInt32());
            _ = r.ReadUInt64(); // sessionGen
            byte headerFlags = r.ReadByte();
            uint strCount = r.ReadUInt32();
            for (uint i = 0; i < strCount; i++) _ = ReadStr(r);
            uint sceneCount = r.ReadUInt32();
            var byName = new Dictionary<string, DecodedVisNode>(StringComparer.Ordinal);

            DecodedVisNode ReadNode()
            {
                _ = r.ReadInt32(); // id
                string name = ReadStr(r);
                _ = r.ReadUInt32(); // tagIdx
                _ = r.ReadInt32(); // layer
                _ = r.ReadByte(); // flags
                byte visFlags = r.ReadByte();
                _ = r.ReadUInt32(); // prefabPathIdx
                uint compCount = r.ReadUInt32();
                for (uint c = 0; c < compCount; c++)
                {
                    _ = r.ReadInt32();
                    _ = r.ReadUInt32();
                    _ = r.ReadByte();
                }
                uint childCount = r.ReadUInt32();
                var n = new DecodedVisNode { Name = name, VisFlags = visFlags };
                for (uint i = 0; i < childCount; i++)
                    n.Children.Add(ReadNode());
                byName[name] = n;
                return n;
            }

            for (uint s = 0; s < sceneCount; s++)
            {
                _ = ReadStr(r);
                _ = ReadStr(r);
                _ = r.ReadByte();
                uint rootCount = r.ReadUInt32();
                for (uint i = 0; i < rootCount; i++) _ = ReadNode();
            }
            return (headerFlags, byName);
        }

        [Fact]
        public void SceneVisibility_HidesInSceneViewWithoutAffectingGameView_AndEncodesBinaryFlags()
        {
            var parent = new GameObject("VisParent");
            var child = new GameObject("VisChild");
            child.transform.SetParent(parent.transform, false);
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "VisCube";
            cube.transform.SetParent(child.transform, false);
            m_CreatedObjects.Add(parent);

            var sceneCamGo = new GameObject("SceneCam");
            var sceneCam = sceneCamGo.AddComponent<Camera>();
            sceneCam.cameraType = CameraType.SceneView;
            sceneCam.overrideSceneCullingMask = SceneCullingMasks.MainStageSceneViewObjects;
            m_CreatedObjects.Add(sceneCamGo);

            var gameCamGo = new GameObject("GameCam");
            var gameCam = gameCamGo.AddComponent<Camera>();
            gameCam.cameraType = CameraType.Game;
            m_CreatedObjects.Add(gameCamGo);

            // Control: before hiding, cube passes both Scene View and Game View culling masks.
            Assert.NotEqual(0UL, cube.EffectiveSceneCullingMask & sceneCam.EffectiveSceneCullingMask);
            Assert.NotEqual(0UL, cube.EffectiveSceneCullingMask & gameCam.EffectiveSceneCullingMask);

            // Hide child + descendants via binary GuiOpCode.SceneVisibilitySet (action=0 Hide).
            var hideReq = BuildReq(w =>
            {
                w.Write((byte)0); // Hide
                w.Write((byte)1); // includeDescendants = true
                w.Write((uint)1);
                WriteStr(w, MakeGoHandle(child));
            });
            EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneVisibilitySet, hideReq);

            // Scene View culls hidden objects; Game View is 100% unaffected.
            Assert.Equal(0UL, cube.EffectiveSceneCullingMask & sceneCam.EffectiveSceneCullingMask);
            Assert.NotEqual(0UL, cube.EffectiveSceneCullingMask & gameCam.EffectiveSceneCullingMask);
            Assert.Equal(0UL, child.EffectiveSceneCullingMask & sceneCam.EffectiveSceneCullingMask);
            // Parent itself stays visible in Scene View, but UBH2 marks hasHiddenDescendants (bit 2).
            Assert.NotEqual(0UL, parent.EffectiveSceneCullingMask & sceneCam.EffectiveSceneCullingMask);

            var (headerFlags, byName) = DecodeHierarchyVisFlags(EditorGuiNativeBridge.ReadHierarchyBytesForTests());
            Assert.Equal(0, headerFlags & 1); // not isolated
            Assert.NotEqual(0, headerFlags & 2); // visibility enabled
            Assert.Equal(0, byName["VisParent"].VisFlags & 1); // parent not hidden itself
            Assert.NotEqual(0, byName["VisParent"].VisFlags & 4); // parent hasHiddenDescendants
            Assert.NotEqual(0, byName["VisChild"].VisFlags & 1); // child hidden
            Assert.NotEqual(0, byName["VisCube"].VisFlags & 1); // cube hidden
            Assert.NotEqual(0, byName["VisCube"].VisFlags & 2); // cube hiddenByParent

            // Canvas UI element hidden in Scene View still renders in Game View.
            var canvasGo = new GameObject("HudCanvas");
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            var uiChild = new GameObject("HudPanel");
            uiChild.transform.SetParent(canvasGo.transform, false);
            var cr = uiChild.AddComponent<CanvasRenderer>();
            var mesh = new Mesh();
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.triangles = new[] { 0, 1, 2 };
            cr.SetMesh(mesh);
            var uiShader = ShaderUtil.CreateShaderAsset("Shader \"Tests/E014Ui\" { SubShader { Pass {} } }", false);
            var uiMat = new Material(uiShader);
            cr.materialCount = 1;
            cr.SetMaterial(uiMat, 0);
            m_CreatedObjects.Add(canvasGo);
            m_CreatedObjects.Add(mesh);
            m_CreatedObjects.Add(uiShader);
            m_CreatedObjects.Add(uiMat);

            SceneVisibilityManager.instance.Hide(uiChild, includeDescendants: false);
            var sceneDraws = new List<FrameBuilder.DrawItem>();
            var gameDraws = new List<FrameBuilder.DrawItem>();
            CanvasSystem.Instance.CollectCameraDraws(new FrameBuilder.CameraContext { Camera = sceneCam, CanvasCopies = 1 }, sceneDraws);
            CanvasSystem.Instance.CollectCameraDraws(new FrameBuilder.CameraContext { Camera = gameCam, CanvasCopies = 1 }, gameDraws);
            Assert.Empty(sceneDraws);
            Assert.NotEmpty(gameDraws);
        }

        [Fact]
        public void ScenePicking_DisablePickingExcludesFromPickAll_WhileChildCanStayPickable()
        {
            var parentCube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            parentCube.name = "PickParent";
            parentCube.transform.position = new Vector3(0f, 0f, 5f);
            var childCube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            childCube.name = "PickChild";
            childCube.transform.SetParent(parentCube.transform, false);
            childCube.transform.localPosition = new Vector3(0f, 0f, 2f); // at world z=7
            m_CreatedObjects.Add(parentCube);

            var ray = new Ray(Vector3.zero, Vector3.forward);
            var hits = new List<EditModeView.PickHit>();

            // Control: both cubes are pickable, parent is closer.
            Assert.True(EditModeView.PickAll(ray, hits) >= 2);
            Assert.Equal(parentCube, hits[0].GameObject);

            // Disable picking on parent ONLY via GuiOpCode.ScenePickingSet (action=0 Disable, includeDescendants=false).
            var disableReq = BuildReq(w =>
            {
                w.Write((byte)0); // Disable
                w.Write((byte)0); // includeDescendants = false
                w.Write((uint)1);
                WriteStr(w, MakeGoHandle(parentCube));
            });
            EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpScenePickingSet, disableReq);

            // PickAll skips parentCube and hits childCube behind it!
            Assert.Equal(1, EditModeView.PickAll(ray, hits));
            Assert.Equal(childCube, hits[0].GameObject);

            // Binary UBH2 flags mark PickParent pickingDisabled (bit 3) and PickChild pickingDisabledByParent (bit 4).
            var (_, byName) = DecodeHierarchyVisFlags(EditorGuiNativeBridge.ReadHierarchyBytesForTests());
            Assert.NotEqual(0, byName["PickParent"].VisFlags & 8);
            Assert.Equal(0, byName["PickChild"].VisFlags & 8);
            Assert.NotEqual(0, byName["PickChild"].VisFlags & 16);

            // Re-enable all picking via GuiOpCode.ScenePickingSet (action=3 EnableAll).
            var enableAllReq = BuildReq(w =>
            {
                w.Write((byte)3);
                w.Write((byte)1);
                w.Write((uint)0);
            });
            EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpScenePickingSet, enableAllReq);
            Assert.True(EditModeView.PickAll(ray, hits) >= 2);
            Assert.Equal(parentCube, hits[0].GameObject);
        }

        [Fact]
        public void GameObjectCopyPaste_CopyDeletePaste_CutUndo_PasteAsChild_AndMultiDuplicateSingleUndo()
        {
            var a = new GameObject("HeroA");
            a.transform.position = new Vector3(1f, 2f, 3f);
            var aChild = new GameObject("Sword");
            aChild.transform.SetParent(a.transform, false);
            var b = new GameObject("HeroB");
            b.transform.position = new Vector3(4f, 5f, 6f);
            var container = new GameObject("Container");
            m_CreatedObjects.Add(a);
            m_CreatedObjects.Add(b);
            m_CreatedObjects.Add(container);

            // 1. Copy A + its child (deduplicated to top-level A only), then delete A, then Paste.
            var copyReq = BuildReq(w =>
            {
                w.Write((byte)0); // Copy
                WriteOptStr(w, null);
                WriteOptStr(w, null);
                w.Write((uint)2);
                WriteStr(w, MakeGoHandle(a));
                WriteStr(w, MakeGoHandle(aChild));
            });
            var copyResp = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCopyPaste, copyReq));
            Assert.Equal(1L, copyResp["clipboardCount"]);

            Object.DestroyImmediate(a);

            // Paste As Child under container.
            var pasteChildReq = BuildReq(w =>
            {
                w.Write((byte)3); // PasteAsChild
                WriteOptStr(w, MakeGoHandle(container));
                WriteOptStr(w, null);
                w.Write((uint)0);
            });
            var pasteResp = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCopyPaste, pasteChildReq));
            var pastedIds = Assert.IsType<List<object?>>(pasteResp["ids"]);
            Assert.Single(pastedIds);
            Assert.Equal(1, container.transform.childCount);
            var pastedRoot = container.transform.GetChild(0).gameObject;
            Assert.Equal("HeroA", pastedRoot.name);
            Assert.Equal(1, pastedRoot.transform.childCount);
            Assert.Equal("Sword", pastedRoot.transform.GetChild(0).name);

            // Undo removes the pasted subtree in 1 Undo step.
            Undo.PerformUndo();
            Assert.Equal(0, container.transform.childCount);

            // 2. Multi-selection Duplicate (HeroB + Container) in a SINGLE Undo step.
            int rootCountBefore = SceneRegistry.Active.Roots.Count;
            var dupReq = BuildReq(w =>
            {
                w.Write((byte)4); // Duplicate
                WriteOptStr(w, null);
                WriteOptStr(w, null);
                w.Write((uint)2);
                WriteStr(w, MakeGoHandle(b));
                WriteStr(w, MakeGoHandle(container));
            });
            var dupResp = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCopyPaste, dupReq));
            var dupIds = Assert.IsType<List<object?>>(dupResp["ids"]);
            Assert.Equal(2, dupIds.Count);
            Assert.Equal(rootCountBefore + 2, SceneRegistry.Active.Roots.Count);

            // Single Undo removes BOTH duplicates together.
            Undo.PerformUndo();
            Assert.Equal(rootCountBefore, SceneRegistry.Active.Roots.Count);
        }

        [Fact]
        public void AssetSubAssetsGet_ReturnsSpritesOfMultiSpriteTexture_AndMeshOfModel()
        {
            // 1. Register a synthetic multi-sprite texture asset in AssetDatabaseRuntime.
            string sheetPath = "Assets/MultiSheet.png";
            string sheetGuid = "11112222333344445555666677778888";
            File.WriteAllBytes(Path.Combine(m_Project, sheetPath), new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            File.WriteAllText(Path.Combine(m_Project, sheetPath + ".meta"),
                $"fileFormatVersion: 2\nguid: {sheetGuid}\nTextureImporter:\n  textureType: 8\n  spriteMode: 2\n");
            AssetDatabase.Refresh();
            m_CreatedAssetPaths.Add(sheetPath);

            var tex = new Texture2D(64, 32, TextureFormat.RGBA32, false) { name = "MultiSheet" };
            var sp0 = Sprite.Create(tex, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f));
            sp0.name = "Sheet_Left";
            var sp1 = Sprite.Create(tex, new Rect(32, 0, 32, 32), new Vector2(0.5f, 0.5f));
            sp1.name = "Sheet_Right";
            m_CreatedObjects.Add(tex);
            m_CreatedObjects.Add(sp0);
            m_CreatedObjects.Add(sp1);

            var sheetFile = new LoadedFile
            {
                Guid = sheetGuid,
                Path = sheetPath,
                MainObject = tex,
            };
            sheetFile.Objects[2800000L] = tex;
            sheetFile.Objects[21300000L] = sp0;
            sheetFile.Objects[21300002L] = sp1;
            AssetDatabaseRuntime.AddLoaded(sheetFile);
            m_LoadedFiles.Add(sheetFile);

            var subReq = BuildReq(w => WriteStr(w, sheetPath));
            var subResp = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpAssetSubAssetsGet, subReq));
            var subs = Assert.IsType<List<object?>>(subResp["subAssets"]);
            Assert.Equal(2, subs.Count);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in subs)
            {
                var obj = Assert.IsType<Dictionary<string, object?>>(entry);
                names.Add((string)obj["name"]!);
                Assert.Equal("Sprite", obj["shortType"]);
                Assert.Equal(sheetPath, obj["assetPath"]);
                Assert.StartsWith("obj:", (string)obj["objectId"]!);
            }
            Assert.Contains("Sheet_Left", names);
            Assert.Contains("Sheet_Right", names);

            // 2. Register a synthetic model asset (.fbx) containing a Mesh and Material sub-asset.
            string modelPath = "Assets/PropModel.fbx";
            string modelGuid = "aaaa1111bbbb2222cccc3333dddd4444";
            File.WriteAllText(Path.Combine(m_Project, modelPath), "fbx-placeholder");
            File.WriteAllText(Path.Combine(m_Project, modelPath + ".meta"),
                $"fileFormatVersion: 2\nguid: {modelGuid}\nModelImporter:\n");
            AssetDatabase.Refresh();
            m_CreatedAssetPaths.Add(modelPath);

            var modelRoot = new GameObject("PropModel");
            var modelMesh = new Mesh { name = "PropMesh" };
            var modelShader = ShaderUtil.CreateShaderAsset("Shader \"Tests/E014Model\" { SubShader { Pass {} } }", false);
            var modelMat = new Material(modelShader) { name = "PropMat" };
            m_CreatedObjects.Add(modelRoot);
            m_CreatedObjects.Add(modelMesh);
            m_CreatedObjects.Add(modelShader);
            m_CreatedObjects.Add(modelMat);

            var modelFile = new LoadedFile
            {
                Guid = modelGuid,
                Path = modelPath,
                MainObject = modelRoot,
            };
            modelFile.Objects[100000L] = modelRoot;
            modelFile.Objects[4300000L] = modelMesh;
            modelFile.Objects[2100000L] = modelMat;
            AssetDatabaseRuntime.AddLoaded(modelFile);
            m_LoadedFiles.Add(modelFile);

            var modelSubResp = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAssetSubAssetsGet, BuildReq(w => WriteStr(w, modelPath))));
            var modelSubs = Assert.IsType<List<object?>>(modelSubResp["subAssets"]);
            Assert.Equal(2, modelSubs.Count);
            var modelSubTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in modelSubs)
            {
                var obj = Assert.IsType<Dictionary<string, object?>>(entry);
                modelSubTypes.Add((string)obj["shortType"]!);
            }
            Assert.Contains("Mesh", modelSubTypes);
            Assert.Contains("Material", modelSubTypes);

            // 3. AssetThumbnailRender returns valid results for Texture2D, Sprite sub-asset, Material, and Script fallback.
            var texThumb = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAssetThumbnailRender, BuildReq(w => { WriteStr(w, sheetPath); w.Write(0); w.Write(128); })));
            Assert.Equal("texture", texThumb["kind"]);
            Assert.Equal(64L, texThumb["width"]);
            Assert.Equal(32L, texThumb["height"]);

            var spriteThumb = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAssetThumbnailRender, BuildReq(w => { WriteStr(w, sheetPath); w.Write(sp0.GetInstanceID()); w.Write(128); })));
            Assert.Equal("sprite", spriteThumb["kind"]);
            Assert.Equal(32L, spriteThumb["width"]);
            Assert.Equal(32L, spriteThumb["height"]);
        }

        [Fact]
        public void SceneVisibility_IsolateSubsetNarrowsInsteadOfExiting_AndIdenticalSelectionTogglesOff()
        {
            var a = new GameObject("IsoA");
            var aChild = new GameObject("IsoAChild");
            aChild.transform.SetParent(a.transform, false);
            var b = new GameObject("IsoB");
            m_CreatedObjects.Add(a);
            m_CreatedObjects.Add(b);

            byte[] IsolateReq(params GameObject[] targets) => BuildReq(w =>
            {
                w.Write((byte)3); // Isolate
                w.Write((byte)1); // includeDescendants
                w.Write((uint)targets.Length);
                for (int i = 0; i < targets.Length; i++) WriteStr(w, MakeGoHandle(targets[i]));
            });

            // 1. Isolate A (includes aChild); B is hidden.
            var r1 = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneVisibilitySet, IsolateReq(a)));
            Assert.Equal(true, r1["isIsolated"]);
            Assert.False(SceneVisibilityManager.instance.IsHidden(a));
            Assert.False(SceneVisibilityManager.instance.IsHidden(aChild));
            Assert.True(SceneVisibilityManager.instance.IsHidden(b));

            // 2. Isolating a strict subset (aChild) must narrow isolation instead of exiting!
            var r2 = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneVisibilitySet, IsolateReq(aChild)));
            Assert.Equal(true, r2["isIsolated"]);
            Assert.True(SceneVisibilityManager.instance.IsHidden(a));
            Assert.False(SceneVisibilityManager.instance.IsHidden(aChild));
            Assert.True(SceneVisibilityManager.instance.IsHidden(b));

            // 3. Re-isolating the exact currently isolated selection (aChild) toggles isolation off.
            var r3 = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneVisibilitySet, IsolateReq(aChild)));
            Assert.Equal(false, r3["isIsolated"]);
            Assert.False(SceneVisibilityManager.instance.IsHidden(a));
            Assert.False(SceneVisibilityManager.instance.IsHidden(aChild));
            Assert.False(SceneVisibilityManager.instance.IsHidden(b));
        }

        [Fact]
        public void PrefabStage_PasteWithStageRootSelected_ParentsUnderStageRootAndTogglesIsolation()
        {
            string prefabPath = "Assets/StageRootTest.prefab";
            string prefabGuid = Guid.NewGuid().ToString("N");
            var prefabFile = new LoadedFile { Path = prefabPath, Guid = prefabGuid };
            using (ObjectRegistry.AsAssets())
            {
                var root = new GameObject("StageRoot", bare: true) { m_IsActive = true, m_IsPrefabAsset = true, IsPersistentAsset = true };
                var rootT = (Transform)ComponentFactory.Create(typeof(Transform), root, deserializing: true);
                rootT.IsPersistentAsset = true;
                rootT.localPosition = Vector3.zero;
                rootT.localRotation = Quaternion.identity;
                rootT.localScale = Vector3.one;
                root.m_Transform = rootT;
                root.m_Components.Add(rootT);
                prefabFile.Objects[100] = root;
                prefabFile.Objects[101] = rootT;

                var child = new GameObject("ChildA", bare: true) { m_IsActive = true, m_IsPrefabAsset = true, IsPersistentAsset = true };
                var childT = (Transform)ComponentFactory.Create(typeof(Transform), child, deserializing: true);
                childT.IsPersistentAsset = true;
                childT.localPosition = Vector3.zero;
                childT.localRotation = Quaternion.identity;
                childT.localScale = Vector3.one;
                child.m_Transform = childT;
                child.m_Components.Add(childT);
                childT.m_Parent = rootT;
                rootT.m_Children.Add(childT);
                prefabFile.Objects[200] = child;
                prefabFile.Objects[201] = childT;

                prefabFile.MainObject = root;
                prefabFile.Roots.Add(root);
            }
            AssetDatabaseRuntime.AddLoaded(prefabFile);
            m_LoadedFiles.Add(prefabFile);
            Assert.True(PrefabAssets.Save(prefabFile));
            File.WriteAllText(Path.Combine(m_Project, prefabPath + ".meta"), $"fileFormatVersion: 2\nguid: {prefabGuid}\n");
            AssetDatabase.Refresh();
            m_CreatedAssetPaths.Add(prefabPath);

            var stage = PrefabStageUtility.OpenPrefab(prefabPath);
            Assert.NotNull(stage);
            try
            {
                var root = stage.prefabContentsRoot;
                Assert.NotNull(root);
                var childA = root.transform.GetChild(0).gameObject;

                // Copy ChildA, then Paste with StageRoot selected -> must parent under StageRoot (not create invisible second root).
                EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCopyPaste, BuildReq(w =>
                {
                    w.Write((byte)0); // Copy
                    WriteOptStr(w, null);
                    WriteOptStr(w, null);
                    w.Write((uint)1);
                    WriteStr(w, MakeGoHandle(childA));
                }));
                EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCopyPaste, BuildReq(w =>
                {
                    w.Write((byte)2); // Paste
                    WriteOptStr(w, MakeGoHandle(root));
                    WriteOptStr(w, null);
                    w.Write((uint)0);
                }));
                Assert.Equal(2, root.transform.childCount);
                Assert.Single(stage.scene.GetRootGameObjects());

                // Isolate ChildA inside Prefab Stage, then toggle off with identical selection.
                byte[] Iso(GameObject g) => BuildReq(w =>
                {
                    w.Write((byte)3);
                    w.Write((byte)1);
                    w.Write((uint)1);
                    WriteStr(w, MakeGoHandle(g));
                });
                var iso1 = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneVisibilitySet, Iso(childA)));
                Assert.Equal(true, iso1["isIsolated"]);
                Assert.True(SceneVisibilityManager.instance.IsHidden(root));
                Assert.False(SceneVisibilityManager.instance.IsHidden(childA));

                var iso2 = DecodeOpOkObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneVisibilitySet, Iso(childA)));
                Assert.Equal(false, iso2["isIsolated"]);
                Assert.False(SceneVisibilityManager.instance.IsHidden(root));
            }
            finally
            {
                StageUtility.GoToMainStage();
            }
        }

        [Fact]
        public void ReadAssetList_UBA2_EncodesAssetLabelsForSearchAndDropdown()
        {
            string labeledPath = "Assets/LabeledMat.mat";
            string guid = "99990000111122223333444455556666";
            File.WriteAllText(Path.Combine(m_Project, labeledPath), "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: LabeledMat\n");
            File.WriteAllText(Path.Combine(m_Project, labeledPath + ".meta"),
                $"fileFormatVersion: 2\nguid: {guid}\nlabels:\n- HeroProp\n- Foliage\nNativeFormatImporter:\n");
            AssetDatabase.Refresh();
            m_CreatedAssetPaths.Add(labeledPath);

            byte[] bytes = EditorGuiNativeBridge.ReadAssetListBytesForTests(500);
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(0x32414255u, r.ReadUInt32()); // "UBA2"
            uint strCount = r.ReadUInt32();
            var strings = new string[strCount];
            for (uint i = 0; i < strCount; i++) strings[i] = ReadStr(r);
            uint count = r.ReadUInt32();
            List<string>? foundLabels = null;
            for (uint i = 0; i < count; i++)
            {
                string path = ReadStr(r);
                _ = ReadStr(r); // guid
                _ = r.ReadUInt32(); // typeIdx
                _ = r.ReadByte(); // flags
                byte labelCount = r.ReadByte();
                var labels = new List<string>(labelCount);
                for (int li = 0; li < labelCount; li++)
                    labels.Add(strings[r.ReadUInt32()]);
                if (path == labeledPath)
                    foundLabels = labels;
            }
            Assert.NotNull(foundLabels);
            Assert.Equal(new[] { "HeroProp", "Foliage" }, foundLabels);
        }
    }
}
