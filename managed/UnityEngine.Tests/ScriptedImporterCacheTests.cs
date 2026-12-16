using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.VFX;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.U2D;
using UnityEngine.VFX;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class ScriptedImporterCacheTests : IDisposable
    {
        readonly string m_TempRoot;
        readonly string m_AssetsDir;
        readonly string m_UnboundDir;
        readonly string m_PrevProject;
        readonly string m_PrevUnbound;
        readonly string m_PrevUnityVersion;
        readonly string[] m_PrevDefines;
        readonly bool m_PrevCacheEnabled;
        readonly bool m_PrevVfxCacheEnabled;
        readonly BuildTarget m_PrevBuildTarget;
        readonly BuildTargetGroup m_PrevBuildGroup;
        readonly ColorSpace m_PrevColorSpace;
        readonly List<Object> m_Cleanup = new List<Object>();
        readonly List<string> m_CustomDepPrefixes = new List<string>();

        public ScriptedImporterCacheTests()
        {
            m_TempRoot = Path.Combine(Path.GetTempPath(), "unbound-siac-test-" + Guid.NewGuid().ToString("N"));
            m_AssetsDir = Path.Combine(m_TempRoot, "Assets");
            m_UnboundDir = Path.Combine(m_TempRoot, ProjectInfo.UnboundFolder);
            Directory.CreateDirectory(m_AssetsDir);
            Directory.CreateDirectory(m_UnboundDir);

            m_PrevProject = ProjectInfo.ProjectPath;
            m_PrevUnbound = ProjectInfo.UnboundDirectoryPath;
            m_PrevUnityVersion = ProjectInfo.UnityVersion;
            m_PrevDefines = ProjectInfo.Defines;
            m_PrevCacheEnabled = ScriptedImporterArtifactCache.Enabled;
            m_PrevVfxCacheEnabled = VisualEffectCompiledCache.Enabled;
            m_PrevBuildTarget = EditorUserBuildSettingsInfo.ActiveBuildTarget;
            m_PrevBuildGroup = EditorUserBuildSettingsInfo.ActiveGroup;
            m_PrevColorSpace = QualitySettings.activeColorSpace;

            ProjectInfo.ProjectPath = m_TempRoot;
            ProjectInfo.UnboundDirectoryPath = m_UnboundDir;
            ProjectInfo.UnityVersion = TestRelease.Measured;
            ProjectInfo.Defines = new[] { "TEST_DEFINE_A", "TEST_DEFINE_B" };
            ScriptedImporterArtifactCache.Enabled = true;
            ScriptedImporterArtifactCache.ResetStats();
            VisualEffectCompiledCache.Enabled = true;
            VisualEffectCompiledCache.ResetStats();
        }

        public void Dispose()
        {
            foreach (var p in m_CustomDepPrefixes)
            {
                try { AssetDatabase.UnregisterCustomDependencyPrefixFilter(p); }
                catch (Exception) { }
            }
            foreach (var obj in m_Cleanup)
            {
                if (obj != null)
                {
                    try { Object.DestroyImmediate(obj, true); }
                    catch (Exception) { }
                }
            }
            ProjectInfo.ProjectPath = m_PrevProject;
            ProjectInfo.UnboundDirectoryPath = m_PrevUnbound;
            ProjectInfo.UnityVersion = m_PrevUnityVersion;
            ProjectInfo.Defines = m_PrevDefines;
            ScriptedImporterArtifactCache.Enabled = m_PrevCacheEnabled;
            ScriptedImporterArtifactCache.TestScriptedResolver = null;
            ScriptedImporterArtifactCache.ResetStats();
            VisualEffectCompiledCache.Enabled = m_PrevVfxCacheEnabled;
            VisualEffectCompiledCache.ResetStats();
            SetBuildTarget(m_PrevBuildTarget, m_PrevBuildGroup);
            SetColorSpace(m_PrevColorSpace);
            try { if (Directory.Exists(m_TempRoot)) Directory.Delete(m_TempRoot, true); }
            catch (Exception) { }
        }

        static void SetBuildTarget(BuildTarget target, BuildTargetGroup group)
        {
            var t = typeof(EditorUserBuildSettingsInfo);
            t.GetField("ActiveBuildTarget", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.SetValue(null, target);
            t.GetField("ActiveGroup", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.SetValue(null, group);
            t.GetProperty("ActiveBuildTarget", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.SetValue(null, target);
            t.GetProperty("ActiveGroup", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.SetValue(null, group);
        }

        static void SetColorSpace(ColorSpace space) => QualitySettings.s_ColorSpace = space;

        T Track<T>(T obj) where T : Object
        {
            if (obj != null) m_Cleanup.Add(obj);
            return obj;
        }

        void TrackAll(LoadedFile file)
        {
            if (file == null) return;
            foreach (var o in file.Objects.Values)
                if (o != null) m_Cleanup.Add(o);
        }

        AssetDatabaseRuntime.AssetInfo CreateAssetOnDisk(string relPath, string guid, string content, string metaContent = null)
        {
            var full = Path.Combine(m_TempRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, content);
            File.WriteAllText(full + ".meta", metaContent ?? $"fileFormatVersion: 2\nguid: {guid}\nScriptedImporter:\n  userData:\n");
            return new AssetDatabaseRuntime.AssetInfo
            {
                Guid = guid,
                Path = relPath,
                File = full,
                Kind = "scripted",
                Importer = "11111111111111111111111111111111",
                ImporterFileId = 11500000,
            };
        }

        // ------------------------------------------------------------------ Test importer & payload types

        [ScriptedImporter(1, "siactest")]
        sealed class TestImporterV1 : ScriptedImporter
        {
            public override void OnImportAsset(AssetImportContext ctx) { }
        }

        [ScriptedImporter(2, "siactest")]
        sealed class TestImporterV2 : ScriptedImporter
        {
            public override void OnImportAsset(AssetImportContext ctx) { }
        }

        [ScriptedImporter(1, "siaccount")]
        sealed class CountingScriptedImporter : ScriptedImporter
        {
            public int ImportCount;
            public override void OnImportAsset(AssetImportContext ctx)
            {
                ImportCount++;
                var asset = new TextAsset("import-" + ImportCount) { name = Path.GetFileNameWithoutExtension(ctx.assetPath) };
                ctx.AddObjectToAsset("main", asset);
                ctx.SetMainObject(asset);
            }
        }

        interface IPolyNode { string Describe(); }

        [Serializable]
        sealed class PolyBranch : IPolyNode
        {
            public string Label;
            public int Weight;
            public string Describe() => $"{Label}:{Weight}";
        }

        sealed class CyclicPayloadAsset : ScriptableObject, ISerializationCallbackReceiver
        {
            public string Tag;
            public int Number;
            public float[] Scores;
            public CyclicPayloadAsset Peer;
            [SerializeReference] public IPolyNode Node;
            [NonSerialized] public bool AfterDeserializeRan;
            [NonSerialized] public bool AwakeRan;
            [NonSerialized] public bool OnEnableRan;

            public void OnBeforeSerialize() { }
            public void OnAfterDeserialize() => AfterDeserializeRan = true;
            void Awake() => AwakeRan = true;
            void OnEnable() => OnEnableRan = true;
        }

        sealed class TestVfxExternalProcessor : ScriptableObject
        {
            public string Mode;
            [NonSerialized] public bool EnabledOnRestore;
            void OnEnable() => EnabledOnRestore = true;
        }

        // ------------------------------------------------------------------ Tests

        [Fact]
        public void CacheFilesAreStoredStrictlyUnderProjectInfoUnboundDirectory()
        {
            var guid = "a0000000000000000000000000000001";
            var info = CreateAssetOnDisk("Assets/LocationCheck.siactest", guid, "payload-1");

            var text = Track(new TextAsset("hello-cache") { name = "LocationCheck", IsPersistentAsset = true });
            var file = new LoadedFile { Guid = guid, Path = info.Path, MainObject = text };
            file.Objects[1001] = text;

            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, file, scope.Recorder);

            Assert.Equal(1, ScriptedImporterArtifactCache.Saves);

            var cachePath = ScriptedImporterArtifactCache.CacheFilePath(guid);
            Assert.True(File.Exists(cachePath));
            Assert.StartsWith(Path.GetFullPath(m_UnboundDir) + Path.DirectorySeparatorChar, Path.GetFullPath(cachePath));
            Assert.Equal(new[] { "Unbound" }, Directory.GetFileSystemEntries(Path.Combine(m_TempRoot, "Library")).Select(Path.GetFileName).ToArray());
            Assert.Equal(new[] { "Assets", "Library" }, Directory.GetFileSystemEntries(m_TempRoot).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray());
            Assert.Equal(2, Directory.GetFiles(m_AssetsDir, "*", SearchOption.AllDirectories).Length); // only asset + .meta
        }

        [Fact]
        public void RoundTripsCyclicScriptableObjectsSerializeReferenceAndTextAssets()
        {
            var guid = "a0000000000000000000000000000002";
            var info = CreateAssetOnDisk("Assets/Cyclic.siactest", guid, "cyclic-v1");

            var a = Track(ScriptableObject.CreateInstance<CyclicPayloadAsset>());
            a.name = "RootPayload";
            a.hideFlags = HideFlags.None;
            a.IsPersistentAsset = true;
            a.Tag = "alpha";
            a.Number = 42;
            a.Scores = new[] { 1.5f, 2.5f, -3.25f };
            a.Node = new PolyBranch { Label = "leaf", Weight = 7 };

            var b = Track(ScriptableObject.CreateInstance<CyclicPayloadAsset>());
            b.name = "SubPayload";
            b.hideFlags = HideFlags.HideInHierarchy;
            b.IsPersistentAsset = true;
            b.Tag = "beta";
            b.Number = 99;
            b.Peer = a;
            a.Peer = b;

            var txt = Track(new TextAsset(new byte[] { 0, 1, 2, 255, 65, 66 }) { name = "RawBytes", IsPersistentAsset = true });

            var srcFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = a };
            srcFile.Objects[11400001] = a;
            srcFile.Objects[11400002] = b;
            srcFile.Objects[49000001] = txt;

            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);

            Assert.Equal(1, ScriptedImporterArtifactCache.Saves);
            Assert.True(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out var loaded));
            TrackAll(loaded);

            Assert.Equal(1, ScriptedImporterArtifactCache.Hits);
            Assert.Equal(3, loaded.Objects.Count);

            var ra = Assert.IsType<CyclicPayloadAsset>(loaded.MainObject);
            Assert.Same(ra, loaded.Objects[11400001]);
            var rb = Assert.IsType<CyclicPayloadAsset>(loaded.Objects[11400002]);
            var rt = Assert.IsType<TextAsset>(loaded.Objects[49000001]);

            Assert.Equal("RootPayload", ra.name);
            Assert.Equal("alpha", ra.Tag);
            Assert.Equal(42, ra.Number);
            Assert.Equal(new[] { 1.5f, 2.5f, -3.25f }, ra.Scores);
            Assert.True(ra.AfterDeserializeRan);
            Assert.True(ra.AwakeRan);
            Assert.True(ra.OnEnableRan);
            Assert.True(rb.AwakeRan);
            Assert.True(rb.OnEnableRan);
            Assert.IsType<PolyBranch>(ra.Node);
            Assert.Equal("leaf:7", ra.Node.Describe());
            Assert.Same(rb, ra.Peer);
            Assert.Same(ra, rb.Peer);
            Assert.Equal(HideFlags.HideInHierarchy, rb.hideFlags);
            Assert.True(rb.IsPersistentAsset);
            Assert.Equal(new byte[] { 0, 1, 2, 255, 65, 66 }, rt.bytes);
        }

        [Fact]
        public void RoundTripsTexture2DUncompressedBlockCompressedAndSpriteSubAssets()
        {
            var guid = "a0000000000000000000000000000003";
            var info = CreateAssetOnDisk("Assets/Sheet.siactest", guid, "sheet-v1");

            // Uncompressed RGBA32 texture with custom sampler settings.
            var tex = Track(new Texture2D(4, 4, TextureFormat.RGBA32, mipChain: false, linear: false)
            {
                name = "Atlas",
                IsPersistentAsset = true,
                wrapModeU = TextureWrapMode.Clamp,
                wrapModeV = TextureWrapMode.Mirror,
                filterMode = FilterMode.Point,
                anisoLevel = 4,
                mipMapBias = -0.5f,
            });
            var pixels = new Color32[16];
            for (int i = 0; i < 16; i++)
                pixels[i] = new Color32((byte)(i * 15), (byte)(255 - i * 10), (byte)(i * 7), 255);
            tex.SetPixels32(pixels);
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: false);

            // Block-compressed DXT5 texture (4x4 = 1 block = 16 bytes).
            var dxt = Track(new Texture2D(4, 4, TextureFormat.DXT5, mipChain: false, linear: true)
            {
                name = "CompressedTex",
                IsPersistentAsset = true,
            });
            var rawBlocks = new byte[16];
            for (int i = 0; i < rawBlocks.Length; i++) rawBlocks[i] = (byte)(0xA0 + i);
            dxt.LoadRawTextureData(rawBlocks);
            dxt.Apply(updateMipmaps: false, makeNoLongerReadable: false);

            var secondaryTex = Track(new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false)
            {
                name = "SecondaryMask",
                IsPersistentAsset = true,
            });

            var sprite = Track(Sprite.Create(tex, new Rect(0, 0, 4, 4), new Vector2(0.25f, 0.75f), 32f, 0, SpriteMeshType.FullRect, new Vector4(1, 2, 3, 4)));
            sprite.name = "HeroSprite";
            sprite.IsPersistentAsset = true;
            sprite.OverrideGeometry(
                new[] { new Vector2(0, 0), new Vector2(4, 0), new Vector2(4, 4), new Vector2(0, 4) },
                new ushort[] { 0, 1, 2, 0, 2, 3 });
            sprite.OverridePhysicsShape(new List<Vector2[]> { new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1) } });
            sprite.SetSecondaryTextures(new[] { new SecondarySpriteTexture { name = "_MaskTex", texture = secondaryTex } });

            var srcFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = tex };
            srcFile.Objects[2800000] = tex;
            srcFile.Objects[2800001] = dxt;
            srcFile.Objects[2800002] = secondaryTex;
            srcFile.Objects[21300000] = sprite;

            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);

            Assert.True(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out var loaded));
            TrackAll(loaded);

            var rTex = Assert.IsType<Texture2D>(loaded.Objects[2800000]);
            Assert.Equal(4, rTex.width);
            Assert.Equal(4, rTex.height);
            Assert.Equal(TextureFormat.RGBA32, rTex.format);
            Assert.Equal(TextureWrapMode.Clamp, rTex.wrapModeU);
            Assert.Equal(TextureWrapMode.Mirror, rTex.wrapModeV);
            Assert.Equal(FilterMode.Point, rTex.filterMode);
            Assert.Equal(4, rTex.anisoLevel);
            Assert.Equal(-0.5f, rTex.mipMapBias);
            Assert.Equal(pixels, rTex.GetPixels32());

            var rDxt = Assert.IsType<Texture2D>(loaded.Objects[2800001]);
            Assert.Equal(TextureFormat.DXT5, rDxt.format);
            Assert.Equal(rawBlocks, rDxt.GetRawTextureData());

            var rSprite = Assert.IsType<Sprite>(loaded.Objects[21300000]);
            Assert.Same(rTex, rSprite.texture);
            Assert.Equal(new Rect(0, 0, 4, 4), rSprite.rect);
            Assert.Equal(32f, rSprite.pixelsPerUnit);
            Assert.Equal(new Vector4(1, 2, 3, 4), rSprite.border);
            Assert.Equal(4, rSprite.vertices.Length);
            Assert.Equal(6, rSprite.triangles.Length);
            Assert.Equal(1, rSprite.GetPhysicsShapeCount());
            var secOut = new SecondarySpriteTexture[1];
            Assert.Equal(1, rSprite.GetSecondaryTextures(secOut));
            Assert.Equal("_MaskTex", secOut[0].name);
            Assert.Same(loaded.Objects[2800002], secOut[0].texture);
        }

        [Fact]
        public void RoundTripsLargeOverTenMegabyteTexture2DWithoutFalseCorruption()
        {
            var guid = "a0000000000000000000000000000009";
            var info = CreateAssetOnDisk("Assets/LargeAtlas.siactest", guid, "large-v1");

            // 2048x2048 RGBA32 = 16,777,216 bytes (> 10 MB).
            var big = Track(new Texture2D(2048, 2048, TextureFormat.RGBA32, mipChain: false, linear: false)
            {
                name = "LargeAtlas",
                IsPersistentAsset = true,
            });
            var raw = new byte[2048 * 2048 * 4];
            raw[0] = 0x11;
            raw[raw.Length - 1] = 0xEE;
            big.LoadRawTextureData(raw);
            big.Apply(updateMipmaps: false, makeNoLongerReadable: false);

            var srcFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = big };
            srcFile.Objects[2800000] = big;

            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);

            Assert.True(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out var loaded));
            TrackAll(loaded);
            Assert.Equal(0, ScriptedImporterArtifactCache.CorruptRecoveries);
            var restored = Assert.IsType<Texture2D>(loaded.MainObject);
            Assert.Equal(2048, restored.width);
            Assert.Equal(2048, restored.height);
            var restoredRaw = restored.GetRawTextureData();
            Assert.Equal(raw.Length, restoredRaw.Length);
            Assert.Equal(0x11, restoredRaw[0]);
            Assert.Equal(0xEE, restoredRaw[restoredRaw.Length - 1]);
        }

        [Fact]
        public void RoundTripsMeshHierarchyMaterialAndSpeedTreeWindAssets()
        {
            var guid = "a0000000000000000000000000000004";
            var info = CreateAssetOnDisk("Assets/Tree.siactest", guid, "tree-v1");

            var mesh = Track(new Mesh { name = "TreeMesh", IsPersistentAsset = true });
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.normals = new[] { Vector3.forward, Vector3.forward, Vector3.forward };
            mesh.tangents = new[] { new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1) };
            mesh.uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1) };
            mesh.colors = new[] { Color.red, Color.green, Color.blue };
            mesh.triangles = new[] { 0, 1, 2 };
            mesh.boneWeights = new[]
            {
                new BoneWeight { boneIndex0 = 0, weight0 = 1f },
                new BoneWeight { boneIndex0 = 0, weight0 = 0.5f, boneIndex1 = 1, weight1 = 0.5f },
                new BoneWeight { boneIndex0 = 1, weight0 = 1f },
            };
            mesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.Translate(new Vector3(0, 2, 0)) };
            mesh.AddBlendShapeFrame("Sway", 100f,
                new[] { Vector3.zero, new Vector3(0.1f, 0, 0), new Vector3(0.2f, 0, 0) }, null, null);
            mesh.RecalculateBounds();

            var shader = Track(ShaderUtil.CreateShaderAsset(new AssetImportContext(info.Path),
                "Shader \"Test/SIACTree\" { Properties { _Cutoff (\"Alpha Cutoff\", Range(0, 1)) = 0.5 } SubShader { Pass {} } }", false));
            shader.name = "Test/SIACTree";
            shader.maximumLOD = 300;
            shader.IsPersistentAsset = true;
            var genFile = GeneratedShaders.FileOf(shader);
            Assert.False(string.IsNullOrEmpty(genFile));

            var mat = Track(new Material(shader) { name = "BarkMat", IsPersistentAsset = true, enableInstancing = true });
            mat.SetFloat("_Cutoff", 0.45f);
            mat.EnableKeyword("_ALPHATEST_ON");

            var cfg = new SpeedTreeWindConfig9 { strengthResponse = 6.25f, gustFrequency = 0.8f };
            var wind = Track(new SpeedTreeWindAsset(1, cfg) { name = "WindAsset", IsPersistentAsset = true });

            var root = Track(new GameObject("TreeRoot") { IsPersistentAsset = true });
            root.transform.IsPersistentAsset = true;
            var lod0 = new GameObject("LOD0") { IsPersistentAsset = true };
            lod0.transform.IsPersistentAsset = true;
            lod0.transform.SetParent(root.transform, false);
            lod0.transform.localPosition = new Vector3(1, 2, 3);
            var mf = lod0.AddComponent<MeshFilter>();
            mf.IsPersistentAsset = true;
            mf.sharedMesh = mesh;
            mf.SetHideFlagsQuietly(HideFlags.HideInInspector | HideFlags.NotEditable);
            var mr = lod0.AddComponent<MeshRenderer>();
            mr.IsPersistentAsset = true;
            mr.sharedMaterial = mat;

            var srcFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = root };
            srcFile.Objects[100001] = root;
            srcFile.Objects[400001] = root.transform;
            srcFile.Objects[100002] = lod0;
            srcFile.Objects[400002] = lod0.transform;
            srcFile.Objects[3300001] = mf;
            srcFile.Objects[2300001] = mr;
            srcFile.Objects[4300001] = mesh;
            srcFile.Objects[4800001] = shader;
            srcFile.Objects[2100001] = mat;
            srcFile.Objects[22800001] = wind;

            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);

            // Delete the generated .shader file on disk to prove cache load restores it cleanly.
            if (File.Exists(genFile)) File.Delete(genFile);

            Assert.True(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out var loaded));
            TrackAll(loaded);

            var rRoot = Assert.IsType<GameObject>(loaded.MainObject);
            Assert.Equal("TreeRoot", rRoot.name);
            Assert.Equal(1, rRoot.transform.childCount);
            var rLod0 = rRoot.transform.GetChild(0).gameObject;
            Assert.Equal("LOD0", rLod0.name);
            Assert.Equal(new Vector3(1, 2, 3), rLod0.transform.localPosition);

            var rMesh = Assert.IsType<Mesh>(loaded.Objects[4300001]);
            Assert.Equal(3, rMesh.vertexCount);
            Assert.Equal(new[] { 0, 1, 2 }, rMesh.triangles);
            Assert.Equal(1, rMesh.blendShapeCount);
            Assert.Equal("Sway", rMesh.GetBlendShapeName(0));
            Assert.Equal(2, rMesh.bindposes.Length);
            Assert.Same(rMesh, rLod0.GetComponent<MeshFilter>().sharedMesh);

            var rShader = Assert.IsType<Shader>(loaded.Objects[4800001]);
            Assert.Equal("Test/SIACTree", rShader.name);
            Assert.Equal(300, rShader.maximumLOD);
            Assert.Equal(1, rShader.GetPropertyCount());
            Assert.Equal("_Cutoff", rShader.GetPropertyName(0));
            Assert.Equal(HideFlags.HideInInspector | HideFlags.NotEditable, rLod0.GetComponent<MeshFilter>().hideFlags);
            var restoredShaderFile = GeneratedShaders.FileOf(rShader);
            Assert.False(string.IsNullOrEmpty(restoredShaderFile));
            Assert.True(File.Exists(restoredShaderFile));

            var rMat = Assert.IsType<Material>(loaded.Objects[2100001]);
            Assert.Same(rShader, rMat.shader);
            Assert.True(rMat.enableInstancing);
            Assert.Equal(0.45f, rMat.GetFloat("_Cutoff"), 3);
            Assert.True(rMat.IsKeywordEnabled("_ALPHATEST_ON"));
            Assert.Same(rMat, rLod0.GetComponent<MeshRenderer>().sharedMaterial);

            var rWind = Assert.IsType<SpeedTreeWindAsset>(loaded.Objects[22800001]);
            Assert.Equal(1, rWind.Version);
            Assert.Equal(6.25f, rWind.Config.strengthResponse);
            Assert.Equal(0.8f, rWind.Config.gustFrequency);
        }

        [Fact]
        public void InvalidatesOnSourceMetaDependencyCustomDepVersionFamilyTargetDefinesAndBypass()
        {
            var guid = "a0000000000000000000000000000005";
            var info = CreateAssetOnDisk("Assets/DepAsset.siactest", guid, "src-v1");
            var depPath = "Assets/Included.hlsl";
            var depFull = Path.Combine(m_TempRoot, "Assets", "Included.hlsl");
            File.WriteAllText(depFull, "float x = 1.0;");
            var missingDepPath = "Assets/FutureInclude.hlsl";
            var missingDepFull = Path.Combine(m_TempRoot, "Assets", "FutureInclude.hlsl");

            const string customKey = "siac_test/theme";
            m_CustomDepPrefixes.Add("siac_test/");
            AssetDatabase.RegisterCustomDependency(customKey, Hash128.Compute("dark"));

            var text = Track(new TextAsset("compiled-output") { name = "DepAsset", IsPersistentAsset = true });
            var srcFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = text };
            srcFile.Objects[1] = text;

            void SaveFresh()
            {
                using var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path);
                ScriptedImporterArtifactCache.RecordSourcePath(depPath);
                ScriptedImporterArtifactCache.RecordSourcePath(missingDepPath);
                ScriptedImporterArtifactCache.RecordCustomDependency(customKey);
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);
            }

            SaveFresh();
            Assert.True(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out var hit1));
            TrackAll(hit1);

            // 1. Source asset edit invalidates.
            File.WriteAllText(info.File, "src-v2");
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            SaveFresh();
            Assert.True(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out var hit2));
            TrackAll(hit2);

            // 2. .meta edit invalidates.
            File.WriteAllText(info.File + ".meta", $"fileFormatVersion: 2\nguid: {guid}\nScriptedImporter:\n  userData: changed\n");
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            SaveFresh();

            // 3. Declared source dependency edit invalidates.
            File.WriteAllText(depFull, "float x = 2.0;");
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            SaveFresh();

            // 4. Previously missing source dependency created on disk invalidates!
            File.WriteAllText(missingDepFull, "float y = 3.0;");
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            SaveFresh();

            // 5. Custom dependency hash change invalidates.
            AssetDatabase.RegisterCustomDependency(customKey, Hash128.Compute("light"));
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            SaveFresh();

            // 6. Custom dependency unregistered invalidates.
            AssetDatabase.UnregisterCustomDependencyPrefixFilter("siac_test/");
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            AssetDatabase.RegisterCustomDependency(customKey, Hash128.Compute("light"));
            SaveFresh();

            // 7. ScriptedImporterAttribute.version bump invalidates.
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV2), out _));

            // 8. Compat.Family / UnityVersion change invalidates.
            using (TestRelease.Pin(TestRelease.Unmeasured))
                Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));

            // 9. Scripting defines change invalidates.
            ProjectInfo.Defines = new[] { "TEST_DEFINE_A", "TEST_DEFINE_C" };
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            ProjectInfo.Defines = new[] { "TEST_DEFINE_A", "TEST_DEFINE_B" };

            // 10. Build target change uses a distinct key/file and misses.
            var altTarget = m_PrevBuildTarget == BuildTarget.Android ? BuildTarget.StandaloneLinux64 : BuildTarget.Android;
            var altGroup = altTarget == BuildTarget.Android ? BuildTargetGroup.Android : BuildTargetGroup.Standalone;
            SetBuildTarget(altTarget, altGroup);
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            SetBuildTarget(m_PrevBuildTarget, m_PrevBuildGroup);

            // 10b. Active color space change invalidates.
            var altColorSpace = m_PrevColorSpace == ColorSpace.Linear ? ColorSpace.Gamma : ColorSpace.Linear;
            SetColorSpace(altColorSpace);
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            SetColorSpace(m_PrevColorSpace);

            // Confirm still valid when restored.
            Assert.True(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out var hit3));
            TrackAll(hit3);
        }

        [Fact]
        public void RecoversFromCorruptOrTruncatedCacheFilesAndSkipsErrorsOrUnsupportedObjects()
        {
            var guid = "a0000000000000000000000000000006";
            var info = CreateAssetOnDisk("Assets/Corrupt.siactest", guid, "payload");
            var text = Track(new TextAsset("ok") { name = "Corrupt", IsPersistentAsset = true });
            var srcFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = text };
            srcFile.Objects[1] = text;

            // Completed import with LogImportError caches its artifact + missing dependency manifest
            // so warm reopen does not re-import/re-log unchanged broken graphs, and invalidates as soon
            // as the missing dependency appears.
            const string missingSubGraphGuid = "f0957049f98e4c940b626db68bc97031";
            const string missingSubGraphPath = "Assets/MissingSubGraph.siactest";
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
            {
                ScriptedImporterArtifactCache.RecordSourcePath(missingSubGraphPath);
                var ctx = new AssetImportContext(info.Path);
                ctx.LogImportError("missing dependency");
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);
            }
            Assert.Equal(1, ScriptedImporterArtifactCache.Saves);
            Assert.True(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guid)));
            Assert.True(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out var errCached));
            TrackAll(errCached);

            // Control: creating the previously missing dependency invalidates the cached error entry.
            var createdDep = CreateAssetOnDisk(missingSubGraphPath, missingSubGraphGuid, "subgraph");
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            File.Delete(createdDep.File);
            File.Delete(createdDep.File + ".meta");
            ScriptedImporterArtifactCache.InvalidateAsset(guid);

            // Unhandled exception skips writing cache entry.
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
            {
                ScriptedImporterArtifactCache.RecordUnhandledException();
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);
            }
            Assert.Equal(1, ScriptedImporterArtifactCache.Skips);
            Assert.False(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guid)));

            // Unsupported object type skips writing cache entry cleanly.
            var opaque = Track(new RenderTexture(4, 4, 0) { name = "OpaqueRT" });
            var badFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = opaque };
            badFile.Objects[1] = opaque;
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, badFile, scope.Recorder);
            Assert.Equal(2, ScriptedImporterArtifactCache.Skips);
            Assert.False(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guid)));

            // Unlocatable live external reference skips cleanly instead of dropping the reference to null.
            var orphanPeer = Track(ScriptableObject.CreateInstance<CyclicPayloadAsset>());
            orphanPeer.name = "UnregisteredOrphan";
            var refHolder = Track(ScriptableObject.CreateInstance<CyclicPayloadAsset>());
            refHolder.name = "Holder";
            refHolder.Peer = orphanPeer;
            var unlocatableFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = refHolder };
            unlocatableFile.Objects[1] = refHolder;
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, unlocatableFile, scope.Recorder);
            Assert.Equal(3, ScriptedImporterArtifactCache.Skips);
            Assert.False(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guid)));

            // Write a valid entry, then verify subsequent skip on unhandled exception deletes the stale cache file!
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);
            var cachePath = ScriptedImporterArtifactCache.CacheFilePath(guid);
            Assert.True(File.Exists(cachePath));

            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
            {
                ScriptedImporterArtifactCache.RecordUnhandledException();
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);
            }
            Assert.False(File.Exists(cachePath));

            // Non-script engine ScriptableObject (e.g. VisualTreeAsset) skips cleanly instead of dropping internal state.
            var vta = Track(ScriptableObject.CreateInstance<UnityEngine.UIElements.VisualTreeAsset>());
            vta.name = "UnsupportedUxml";
            var vtaFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = vta };
            vtaFile.Objects[1] = vta;
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, vtaFile, scope.Recorder);
            Assert.False(File.Exists(cachePath));

            // Mesh with custom index buffer skips cleanly instead of dropping buffer state.
            var customMesh = Track(new Mesh { name = "CustomIndexBufferMesh", IsPersistentAsset = true });
            customMesh.SetIndexBufferParams(3, IndexFormat.UInt16);
            var meshFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = customMesh };
            meshFile.Objects[1] = customMesh;
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, meshFile, scope.Recorder);
            Assert.False(File.Exists(cachePath));

            // Write a valid entry, then corrupt it on disk and verify automatic recovery + deletion.
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                ScriptedImporterArtifactCache.TrySave(info, typeof(TestImporterV1), null, srcFile, scope.Recorder);
            Assert.True(File.Exists(cachePath));

            File.WriteAllBytes(cachePath, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01 });
            Assert.False(ScriptedImporterArtifactCache.TryLoad(info, typeof(TestImporterV1), out _));
            Assert.Equal(1, ScriptedImporterArtifactCache.CorruptRecoveries);
            Assert.False(File.Exists(cachePath));
        }

        [Fact]
        public void TransitiveScriptedDependencyInvalidatesEvenAfterEarlierValidationInSameSession()
        {
            var guidA1 = "c0000000000000000000000000000001";
            var guidA2 = "c0000000000000000000000000000002";
            var guidB = "c0000000000000000000000000000003";
            var infoA1 = CreateAssetOnDisk("Assets/GraphA1.siactest", guidA1, "graph-a1");
            var infoA2 = CreateAssetOnDisk("Assets/GraphA2.siactest", guidA2, "graph-a2");
            var infoB = CreateAssetOnDisk("Assets/SubGraphB.siactest", guidB, "subgraph-b");
            var includeCPath = "Assets/IncludeC.hlsl";
            var includeCFull = Path.Combine(m_TempRoot, "Assets", "IncludeC.hlsl");
            File.WriteAllText(includeCFull, "float k = 1.0;");

            var map = new Dictionary<string, (AssetDatabaseRuntime.AssetInfo, Type)>(StringComparer.OrdinalIgnoreCase)
            {
                [guidA1] = (infoA1, typeof(TestImporterV1)),
                [guidA2] = (infoA2, typeof(TestImporterV1)),
                [guidB] = (infoB, typeof(TestImporterV1)),
            };
            ScriptedImporterArtifactCache.TestScriptedResolver = g => map.TryGetValue(g, out var v) ? v : null;

            LoadedFile MakeFile(string g, string p, string label)
            {
                var t = Track(new TextAsset(label) { name = label, IsPersistentAsset = true });
                var f = new LoadedFile { Guid = g, Path = p, MainObject = t };
                f.Objects[1] = t;
                return f;
            }

            // Cache B depending on IncludeC.hlsl.
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidB, infoB.Path))
            {
                ScriptedImporterArtifactCache.RecordSourcePath(includeCPath);
                ScriptedImporterArtifactCache.TrySave(infoB, typeof(TestImporterV1), null, MakeFile(guidB, infoB.Path, "B"), scope.Recorder);
            }
            // Cache A1 and A2 depending on scripted artifact B.
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidA1, infoA1.Path))
            {
                ScriptedImporterArtifactCache.RecordArtifactGuid(guidB);
                ScriptedImporterArtifactCache.TrySave(infoA1, typeof(TestImporterV1), null, MakeFile(guidA1, infoA1.Path, "A1"), scope.Recorder);
            }
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidA2, infoA2.Path))
            {
                ScriptedImporterArtifactCache.RecordArtifactGuid(guidB);
                ScriptedImporterArtifactCache.TrySave(infoA2, typeof(TestImporterV1), null, MakeFile(guidA2, infoA2.Path, "A2"), scope.Recorder);
            }

            // Validate A1 first (validates B -> IncludeC).
            Assert.True(ScriptedImporterArtifactCache.TryLoad(infoA1, typeof(TestImporterV1), out var hitA1));
            TrackAll(hitA1);

            // Modify IncludeC.hlsl directly on disk (without touching B or calling Invalidate).
            File.WriteAllText(includeCFull, "float k = 2.0;");

            // Loading A2 in the same session MUST NOT get a stale hit from any cross-call validated-stamp memo!
            Assert.False(ScriptedImporterArtifactCache.TryLoad(infoA2, typeof(TestImporterV1), out _));
        }

        [Fact]
        public void VisualEffectCompiledCacheRoundTripsAndInvalidatesOnSourceVfxManagerAndCorruption()
        {
            var prevCompileHook = VisualEffectResource.onCompileResource;
            VisualEffectResource.onCompileResource = _ => { };
            try
            {
                var guid = "b0000000000000000000000000000001";
                var info = CreateAssetOnDisk("Assets/Spark.vfx", guid, "%YAML 1.1\n# vfx-v1\n");
                info.Kind = "vfx";
                var settingsDir = Path.Combine(m_TempRoot, "ProjectSettings");
                Directory.CreateDirectory(settingsDir);
                var vfxMgrPath = Path.Combine(settingsDir, "VFXManager.asset");
                File.WriteAllText(vfxMgrPath, "%YAML 1.1\nVFXManager:\n  m_FixedTimeStep: 0.0166667\n");

                var shader = Track(ShaderUtil.CreateShaderAsset("Shader \"Hidden/VFX/SparkTest\" { SubShader { Pass {} } }", false));
                shader.name = "Hidden/VFX/SparkTest";
                shader.IsPersistentAsset = true;
                var mat = Track(new Material(shader) { name = "SparkMat", IsPersistentAsset = true });
                var extProc = Track(ScriptableObject.CreateInstance<TestVfxExternalProcessor>());
                extProc.name = "SpawnerCallback";
                extProc.Mode = "Burst";
                var depGuid = "b0000000000000000000000000000002";
                var depInfo = CreateAssetOnDisk("Assets/SparkSub.vfxoperator", depGuid, "# subgraph v1\n");
                depInfo.Kind = "vfx";
                ScriptedImporterArtifactCache.TestScriptedResolver = g =>
                    string.Equals(g, depGuid, StringComparison.OrdinalIgnoreCase) ? (depInfo, null) : null;

                var curve = new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(1f, 2.5f));
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(Color.red, 0f), new GradientColorKey(Color.cyan, 1f) },
                    new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0f, 1f) });

                var data = new VisualEffectCompiledData
                {
                    CompiledVersion = 4,
                    ShadowCastingMode = ShadowCastingMode.On,
                    MotionVectorGenerationMode = MotionVectorGenerationMode.Object,
                    InstancingDisabledReason = VFXInstancingDisabledReason.None,
                    Expressions = VfxDescConverters.ToRuntime(new[]
                    {
                        new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, 0 } },
                        new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 1, 0, 0, 0 } },
                        new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 2, 0, 0, 0 } },
                    }),
                    Values = VfxDescConverters.ToRuntimeValues(new VFXExpressionValueContainerDesc[]
                    {
                        new VFXExpressionValueContainerDesc<float> { expressionIndex = 0, value = 3.5f },
                        new VFXExpressionValueContainerDesc<AnimationCurve> { expressionIndex = 1, value = curve },
                        new VFXExpressionValueContainerDesc<Gradient> { expressionIndex = 2, value = grad },
                    }),
                    Exposed = VfxDescConverters.ToRuntime(new[] { new VFXExposedMapping { mapping = new VFXMapping("Rate", 0) } }),
                    Systems = VfxDescConverters.ToRuntime(new[]
                    {
                        new VFXEditorSystemDesc
                        {
                            name = "SparkSystem",
                            type = VFXSystemType.Particle,
                            flags = VFXSystemFlag.SystemHasKill,
                            capacity = 256,
                            tasks = new[]
                            {
                                new VFXEditorTaskDesc { type = VFXTaskType.ParticleQuadOutput },
                                new VFXEditorTaskDesc { type = VFXTaskType.Spawner },
                            }
                        }
                    }),
                    Processors = new[] { new Object[] { mat, extProc } },
                    OutputRefusals = new[] { new string[] { null, null } },
                    Events = VfxDescConverters.ToRuntime(new[] { new VFXEventDesc { name = "OnPlay", startSystems = new uint[] { 0 } } }),
                    CpuBuffers = VfxDescConverters.ToRuntime(new[] { new VFXCPUBufferDesc { capacity = 1, stride = 4 } }),
                    CpuInitialWords = new[] { new uint[] { 0x12345678u } },
                };
                data.Seal();

                var asset = Track(VisualEffectAsset.Create());
                asset.name = "Spark";
                asset.IsPersistentAsset = true;
                asset.m_Settings = new VisualEffectSettings
                {
                    CullingFlags = VFXCullingFlags.CullSimulation | VFXCullingFlags.CullBoundsUpdate,
                    UpdateMode = VFXUpdateMode.FixedDeltaAndExactTime,
                    PreWarmDeltaTime = 0.05f,
                    PreWarmStepCount = 12,
                    InitialEventName = "OnPlay",
                    InstancingMode = VFXInstancingMode.Auto,
                    InstancingCapacity = 64,
                };
                asset.m_Data = data;
                asset.m_ShaderSourceIndices = new[] { new[] { 0, -1 } };
                asset.m_Imported = new Object[] { shader, mat };

                var resource = Track(new VisualEffectResource());
                resource.m_Object = asset;
                resource.m_AssetGuid = guid;
                EditorUtility.ClearDirty(resource);

                var srcFile = new LoadedFile { Guid = guid, Path = info.Path, MainObject = asset };
                srcFile.Objects[VisualEffectImports.AssetFileId] = asset;
                srcFile.Objects[4800001] = shader;
                srcFile.Objects[2100001] = mat;

                // Dirty resource must NOT be cached.
                EditorUtility.SetDirty(resource);
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                    VisualEffectCompiledCache.TrySave(info, resource, asset, srcFile, scope.Recorder);
                Assert.Equal(1, VisualEffectCompiledCache.Skips);
                Assert.False(File.Exists(VisualEffectCompiledCache.CacheFilePath(guid)));

                // Clean resource caches cleanly under ProjectInfo.UnboundDirectory.
                EditorUtility.ClearDirty(resource);
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                {
                    ScriptedImporterArtifactCache.RecordObservedAsset(depGuid);
                    VisualEffectCompiledCache.TrySave(info, resource, asset, srcFile, scope.Recorder);
                }
                Assert.Equal(1, VisualEffectCompiledCache.Saves);
                var cachePath = VisualEffectCompiledCache.CacheFilePath(guid);
                Assert.True(File.Exists(cachePath));
                Assert.StartsWith(Path.GetFullPath(m_UnboundDir) + Path.DirectorySeparatorChar, Path.GetFullPath(cachePath));

                // Warm cache hit restores compiled data, settings, curves/gradients, imported objects, and externalProcessor.
                Assert.True(VisualEffectCompiledCache.TryLoad(info, out var loaded));
                TrackAll(loaded);
                Assert.Equal(1, VisualEffectCompiledCache.Hits);
                var rAsset = Assert.IsType<VisualEffectAsset>(loaded.MainObject);
                Assert.Equal(12u, rAsset.m_Settings.PreWarmStepCount);
                Assert.Equal(0.05f, rAsset.m_Settings.PreWarmDeltaTime);
                Assert.Equal("OnPlay", rAsset.m_Settings.InitialEventName);
                Assert.Equal(4u, rAsset.m_Data.CompiledVersion);
                Assert.Single(rAsset.m_Data.Systems);
                Assert.Equal("SparkSystem", rAsset.m_Data.Systems[0].name);
                Assert.Equal(256u, rAsset.m_Data.Systems[0].capacity);
                Assert.Equal(3.5f, Assert.IsType<Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<float>>(rAsset.m_Data.Values[0]).value);
                Assert.Equal(2.5f, Assert.IsType<Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<AnimationCurve>>(rAsset.m_Data.Values[1]).value.Evaluate(1f), 3);
                Assert.Equal(new Color(0f, 1f, 1f, 0f), Assert.IsType<Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<Gradient>>(rAsset.m_Data.Values[2]).value.Evaluate(1f));
                Assert.Equal(0x12345678u, rAsset.m_Data.CpuInitialWords[0][0]);
                Assert.Equal(2, rAsset.m_Imported.Length);
                Assert.Same(loaded.Objects[2100001], rAsset.m_Data.Processors[0][0]);
                var rExtProc = Assert.IsType<TestVfxExternalProcessor>(rAsset.m_Data.Processors[0][1]);
                Assert.Equal("Burst", rExtProc.Mode);
                Assert.True(rExtProc.EnabledOnRestore);

                // Editing an observed subgraph dependency invalidates cache!
                File.WriteAllText(depInfo.File, "# subgraph v2\n");
                Assert.False(VisualEffectCompiledCache.TryLoad(info, out _));

                // Re-save and verify editing VFXManager.asset invalidates cache!
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                {
                    ScriptedImporterArtifactCache.RecordObservedAsset(depGuid);
                    VisualEffectCompiledCache.TrySave(info, resource, asset, srcFile, scope.Recorder);
                }
                File.WriteAllText(vfxMgrPath, "%YAML 1.1\nVFXManager:\n  m_FixedTimeStep: 0.0333333\n");
                Assert.False(VisualEffectCompiledCache.TryLoad(info, out _));

                // Re-save and verify .vfx source edit invalidates cache.
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                    VisualEffectCompiledCache.TrySave(info, resource, asset, srcFile, scope.Recorder);
                File.WriteAllText(info.File, "%YAML 1.1\n# vfx-v2\n");
                Assert.False(VisualEffectCompiledCache.TryLoad(info, out _));

                // Re-save, corrupt file on disk, and verify corrupt recovery deletes file cleanly.
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, info.Path))
                    VisualEffectCompiledCache.TrySave(info, resource, asset, srcFile, scope.Recorder);
                File.WriteAllBytes(cachePath, new byte[] { 0x01, 0x02, 0x03 });
                Assert.False(VisualEffectCompiledCache.TryLoad(info, out _));
                Assert.Equal(1, VisualEffectCompiledCache.CorruptRecoveries);
                Assert.False(File.Exists(cachePath));
            }
            finally
            {
                VisualEffectResource.onCompileResource = prevCompileHook;
            }
        }

        LoadedFile ImportOrLoadCached(AssetDatabaseRuntime.AssetInfo info, CountingScriptedImporter importer)
        {
            if (ScriptedImporterArtifactCache.TryLoad(info, typeof(CountingScriptedImporter), out var cached))
            {
                TrackAll(cached);
                return cached;
            }
            var ctx = new AssetImportContext(info.Path);
            ScriptedImporterArtifactCache.DependencyRecorder recorded;
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(info.Guid, info.Path))
            {
                recorded = scope.Recorder;
                importer.OnImportAsset(ctx);
            }
            var file = new LoadedFile { Guid = info.Guid, Path = info.Path, MainObject = ctx.mainObject };
            foreach (var (id, obj) in ctx.m_Objects)
                file.Objects[ScriptedImports.FileId(id, obj)] = obj;
            TrackAll(file);
            ScriptedImporterArtifactCache.TrySave(info, typeof(CountingScriptedImporter), importer, file, recorded);
            return file;
        }

        [Fact]
        public void SaveAndReimportRerunsScriptedImporterWhenUnchangedAndRefreshesCache()
        {
            const string guid = "d0000000000000000000000000000001";
            const string path = "Assets/Counted.siaccount";
            var info = CreateAssetOnDisk(path, guid, "same-source-bytes");
            using var listing = AssetDatabase.ListForTests(
                "[{\"guid\":\"" + guid + "\",\"path\":\"" + path + "\",\"kind\":\"scripted\"}]");

            CountingScriptedImporter importer;
            using (ObjectRegistry.AsAssets())
                importer = (CountingScriptedImporter)ObjectConstruction.CreateWithBacking(typeof(CountingScriptedImporter));
            Track(importer);
            importer.m_AssetPath = path;

            // 1. Cold import runs OnImportAsset once and populates the cache.
            var first = ImportOrLoadCached(info, importer);
            Assert.Equal(1, importer.ImportCount);
            Assert.Equal("import-1", Assert.IsType<TextAsset>(first.MainObject).text);
            Assert.Equal(1, ScriptedImporterArtifactCache.Saves);

            // 2. Subsequent unchanged cold-process load hits the cache without running OnImportAsset.
            var warm = ImportOrLoadCached(info, importer);
            Assert.Equal(1, importer.ImportCount);
            Assert.Equal(1, ScriptedImporterArtifactCache.Hits);
            Assert.Equal("import-1", Assert.IsType<TextAsset>(warm.MainObject).text);

            // 3. Explicit SaveAndReimport() with unchanged source + .meta bytes MUST re-run OnImportAsset
            //    (as in ScriptedImporterEditor.SaveChanges / AssetImporter.SaveAndReimport).
            importer.SaveAndReimport();
            var second = ImportOrLoadCached(info, importer);
            Assert.Equal(2, importer.ImportCount);
            Assert.Equal("import-2", Assert.IsType<TextAsset>(second.MainObject).text);

            // 4. A second consecutive SaveAndReimport() with unchanged bytes MUST re-run again.
            importer.SaveAndReimport();
            var third = ImportOrLoadCached(info, importer);
            Assert.Equal(3, importer.ImportCount);
            Assert.Equal("import-3", Assert.IsType<TextAsset>(third.MainObject).text);

            // 5. Subsequent cold-process / startup load after forced reimport hits the refreshed cache.
            int hitsBefore = ScriptedImporterArtifactCache.Hits;
            var warmAfterReimport = ImportOrLoadCached(info, importer);
            Assert.Equal(3, importer.ImportCount);
            Assert.Equal(hitsBefore + 1, ScriptedImporterArtifactCache.Hits);
            Assert.Equal("import-3", Assert.IsType<TextAsset>(warmAfterReimport.MainObject).text);

            // 6. Verify the same contract holds under an unmeasured release family (6000.3.0f1).
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                var unmeasuredFirst = ImportOrLoadCached(info, importer);
                Assert.Equal(4, importer.ImportCount);
                Assert.Equal("import-4", Assert.IsType<TextAsset>(unmeasuredFirst.MainObject).text);

                importer.SaveAndReimport();
                var unmeasuredReimported = ImportOrLoadCached(info, importer);
                Assert.Equal(5, importer.ImportCount);
                Assert.Equal("import-5", Assert.IsType<TextAsset>(unmeasuredReimported.MainObject).text);

                int unmeasuredHitsBefore = ScriptedImporterArtifactCache.Hits;
                var unmeasuredWarm = ImportOrLoadCached(info, importer);
                Assert.Equal(5, importer.ImportCount);
                Assert.Equal(unmeasuredHitsBefore + 1, ScriptedImporterArtifactCache.Hits);
                Assert.Equal("import-5", Assert.IsType<TextAsset>(unmeasuredWarm.MainObject).text);
            }
        }

        [Fact]
        public void ImportAssetForceUpdateInvalidatesTargetWithoutInvalidatingUnrelatedOrUnloadedAssets()
        {
            const string guidA = "d0000000000000000000000000000002";
            const string guidB = "d0000000000000000000000000000003";
            const string guidSo = "d0000000000000000000000000000004";
            const string pathA = "Assets/ForcedA.siaccount";
            const string pathB = "Assets/UnrelatedB.siaccount";
            const string pathSo = "Assets/UnloadableSo.siactest";

            var infoA = CreateAssetOnDisk(pathA, guidA, "asset-a");
            var infoB = CreateAssetOnDisk(pathB, guidB, "asset-b");
            var infoSo = CreateAssetOnDisk(pathSo, guidSo, "asset-so");
            using var listing = AssetDatabase.ListForTests(
                "[{\"guid\":\"" + guidA + "\",\"path\":\"" + pathA + "\",\"kind\":\"scripted\"},"
                + "{\"guid\":\"" + guidB + "\",\"path\":\"" + pathB + "\",\"kind\":\"scripted\"},"
                + "{\"guid\":\"" + guidSo + "\",\"path\":\"" + pathSo + "\",\"kind\":\"scripted\"}]");
            AssetDatabase.SetRootsForTests(("Assets", true));

            CountingScriptedImporter impA, impB;
            using (ObjectRegistry.AsAssets())
            {
                impA = (CountingScriptedImporter)ObjectConstruction.CreateWithBacking(typeof(CountingScriptedImporter));
                impB = (CountingScriptedImporter)ObjectConstruction.CreateWithBacking(typeof(CountingScriptedImporter));
            }
            Track(impA);
            Track(impB);
            impA.m_AssetPath = pathA;
            impB.m_AssetPath = pathB;

            try
            {
                // Populate caches for A and B.
                ImportOrLoadCached(infoA, impA);
                ImportOrLoadCached(infoB, impB);
                Assert.Equal(1, impA.ImportCount);
                Assert.Equal(1, impB.ImportCount);

                // Force-reimporting A via AssetDatabase.ImportAsset(pathA, ForceUpdate) invalidates A's cache
                // even when source and .meta bytes are unchanged, while leaving B's cache intact.
                AssetDatabase.ImportAsset(pathA, ImportAssetOptions.ForceUpdate);

                var reimportedA = ImportOrLoadCached(infoA, impA);
                Assert.Equal(2, impA.ImportCount);
                Assert.Equal("import-2", Assert.IsType<TextAsset>(reimportedA.MainObject).text);

                // Unrelated B still hits cache without re-running OnImportAsset.
                int hitsBeforeB = ScriptedImporterArtifactCache.Hits;
                var cachedB = ImportOrLoadCached(infoB, impB);
                Assert.Equal(1, impB.ImportCount);
                Assert.Equal(hitsBeforeB + 1, ScriptedImporterArtifactCache.Hits);
                Assert.Equal("import-1", Assert.IsType<TextAsset>(cachedB.MainObject).text);

                // Subsequent warm load of A hits the updated artifact from the forced reimport.
                int hitsBeforeA = ScriptedImporterArtifactCache.Hits;
                var warmA = ImportOrLoadCached(infoA, impA);
                Assert.Equal(2, impA.ImportCount);
                Assert.Equal(hitsBeforeA + 1, ScriptedImporterArtifactCache.Hits);
                Assert.Equal("import-2", Assert.IsType<TextAsset>(warmA.MainObject).text);

                // Control: Resources.UnloadAsset of a single-ScriptableObject scripted asset evicts RAM
                // without deleting or invalidating the persistent artifact cache.
                var so = Track(ScriptableObject.CreateInstance<CyclicPayloadAsset>());
                so.name = "UnloadableSo";
                so.Tag = "keep-cached";
                so.IsPersistentAsset = true;
                var soFile = AssetDatabaseRuntime.Adopt(guidSo, pathSo, so, 11400001);
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidSo, pathSo))
                    ScriptedImporterArtifactCache.TrySave(infoSo, typeof(TestImporterV1), null, soFile, scope.Recorder);
                Assert.True(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guidSo)));

                Resources.UnloadAsset(so);
                Assert.False(AssetDatabaseRuntime.IsLoaded(guidSo));
                Assert.True(ScriptedImporterArtifactCache.TryLoad(infoSo, typeof(TestImporterV1), out var reloadedSo));
                TrackAll(reloadedSo);
                Assert.Equal("keep-cached", Assert.IsType<CyclicPayloadAsset>(reloadedSo.MainObject).Tag);
            }
            finally
            {
                AssetDatabase.SetRootsForTests(null);
                AssetDatabaseRuntime.Invalidate(guidA);
                AssetDatabaseRuntime.Invalidate(guidB);
                AssetDatabaseRuntime.Invalidate(guidSo);
            }
        }

        [Fact]
        public void InvalidateForReimportClearsVisualEffectCompiledCacheWhenUnchanged()
        {
            var prevCompileHook = VisualEffectResource.onCompileResource;
            VisualEffectResource.onCompileResource = _ => { };
            const string guid = "d0000000000000000000000000000005";
            const string path = "Assets/ReimportSpark.vfx";
            try
            {
                var info = CreateAssetOnDisk(path, guid, "%YAML 1.1\n# vfx-same\n");
                info.Kind = "vfx";
                var data = new VisualEffectCompiledData { CompiledVersion = 4 };
                data.Seal();
                var asset = Track(VisualEffectAsset.Create());
                asset.name = "ReimportSpark";
                asset.IsPersistentAsset = true;
                asset.m_Data = data;
                asset.m_Imported = Array.Empty<Object>();
                var resource = Track(new VisualEffectResource { m_Object = asset, m_AssetGuid = guid });
                EditorUtility.ClearDirty(resource);
                var srcFile = new LoadedFile { Guid = guid, Path = path, MainObject = asset };
                srcFile.Objects[VisualEffectImports.AssetFileId] = asset;

                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, path))
                    VisualEffectCompiledCache.TrySave(info, resource, asset, srcFile, scope.Recorder);
                Assert.True(VisualEffectCompiledCache.TryLoad(info, out var hit1));
                TrackAll(hit1);

                // Explicit AssetDatabaseRuntime.Invalidate(guid) (as called by VisualEffectImporter.SaveAndReimport)
                // invalidates the compiled cache even when source and .meta bytes are unchanged.
                AssetDatabaseRuntime.Invalidate(guid);
                Assert.False(VisualEffectCompiledCache.TryLoad(info, out _));

                // Re-saving restores warm cache hits.
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guid, path))
                    VisualEffectCompiledCache.TrySave(info, resource, asset, srcFile, scope.Recorder);
                Assert.True(VisualEffectCompiledCache.TryLoad(info, out var hit2));
                TrackAll(hit2);
            }
            finally
            {
                VisualEffectResource.onCompileResource = prevCompileHook;
            }
        }

        [Fact]
        public void FailedDeleteFallbackGuardPersistsAcrossThrowingImportUntilOverwriteOrDeleteSucceeds()
        {
            const string guidA = "d0000000000000000000000000000006";
            const string guidB = "d0000000000000000000000000000007";
            const string guidVfx = "d0000000000000000000000000000008";
            var infoA = CreateAssetOnDisk("Assets/LockedA.siaccount", guidA, "locked-a");
            var infoB = CreateAssetOnDisk("Assets/DependentB.siaccount", guidB, "dep-b");
            var infoVfx = CreateAssetOnDisk("Assets/LockedVfx.vfx", guidVfx, "%YAML 1.1\n# locked\n");
            infoVfx.Kind = "vfx";

            var map = new Dictionary<string, (AssetDatabaseRuntime.AssetInfo, Type)>(StringComparer.OrdinalIgnoreCase)
            {
                [guidA] = (infoA, typeof(CountingScriptedImporter)),
                [guidB] = (infoB, typeof(TestImporterV1)),
            };
            ScriptedImporterArtifactCache.TestScriptedResolver = g => map.TryGetValue(g, out var v) ? v : null;

            CountingScriptedImporter impA;
            using (ObjectRegistry.AsAssets())
                impA = (CountingScriptedImporter)ObjectConstruction.CreateWithBacking(typeof(CountingScriptedImporter));
            Track(impA);
            impA.m_AssetPath = infoA.Path;

            var prevCompileHook = VisualEffectResource.onCompileResource;
            VisualEffectResource.onCompileResource = _ => { };
            try
            {
                // Populate cache for A, transitive dependent B, and VFX asset.
                ImportOrLoadCached(infoA, impA);
                Assert.Equal(1, impA.ImportCount);
                var cachePathA = ScriptedImporterArtifactCache.CacheFilePath(guidA);
                Assert.True(File.Exists(cachePathA));

                var txtB = Track(new TextAsset("dep-b-v1") { name = "DependentB", IsPersistentAsset = true });
                var fileB = new LoadedFile { Guid = guidB, Path = infoB.Path, MainObject = txtB };
                fileB.Objects[1] = txtB;
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidB, infoB.Path))
                {
                    ScriptedImporterArtifactCache.RecordArtifactGuid(guidA);
                    ScriptedImporterArtifactCache.TrySave(infoB, typeof(TestImporterV1), null, fileB, scope.Recorder);
                }
                Assert.True(ScriptedImporterArtifactCache.TryLoad(infoB, typeof(TestImporterV1), out var hitB1));
                TrackAll(hitB1);

                var vfxData = new VisualEffectCompiledData { CompiledVersion = 4 };
                vfxData.Seal();
                var vfxAsset = Track(VisualEffectAsset.Create());
                vfxAsset.name = "LockedVfx";
                vfxAsset.IsPersistentAsset = true;
                vfxAsset.m_Data = vfxData;
                vfxAsset.m_Imported = Array.Empty<Object>();
                var vfxRes = Track(new VisualEffectResource { m_Object = vfxAsset, m_AssetGuid = guidVfx });
                EditorUtility.ClearDirty(vfxRes);
                var vfxFile = new LoadedFile { Guid = guidVfx, Path = infoVfx.Path, MainObject = vfxAsset };
                vfxFile.Objects[VisualEffectImports.AssetFileId] = vfxAsset;
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidVfx, infoVfx.Path))
                    VisualEffectCompiledCache.TrySave(infoVfx, vfxRes, vfxAsset, vfxFile, scope.Recorder);
                Assert.True(VisualEffectCompiledCache.TryLoad(infoVfx, out var hitVfx1));
                TrackAll(hitVfx1);

                // Simulate failed File.Delete during explicit reimport invalidation.
                ScriptedImporterArtifactCache.DeleteFileForTests = _ => throw new IOException("simulated lock");
                VisualEffectCompiledCache.DeleteFileForTests = _ => throw new IOException("simulated lock");

                Assert.False(ScriptedImporterArtifactCache.InvalidateAsset(guidA));
                Assert.False(VisualEffectCompiledCache.Invalidate(guidVfx));
                Assert.True(File.Exists(cachePathA));

                // Early-return guards (e.g. cache disabled or null importerType) must NOT consume the guard.
                ScriptedImporterArtifactCache.Enabled = false;
                Assert.False(ScriptedImporterArtifactCache.TryLoad(infoA, typeof(CountingScriptedImporter), out _));
                ScriptedImporterArtifactCache.Enabled = true;
                Assert.False(ScriptedImporterArtifactCache.TryLoad(infoA, null, out _));

                // Repeated TryLoad calls (e.g. when OnImportAsset throws before TrySave) MUST keep missing!
                Assert.False(ScriptedImporterArtifactCache.TryLoad(infoA, typeof(CountingScriptedImporter), out _));
                Assert.False(ScriptedImporterArtifactCache.TryLoad(infoA, typeof(CountingScriptedImporter), out _));

                // Transitive dependent B MUST also miss while A's stale file remains un-overwritten.
                Assert.False(ScriptedImporterArtifactCache.TryLoad(infoB, typeof(TestImporterV1), out _));

                // A TrySave that skips on an unhandled importer exception while delete still fails MUST keep the guard active.
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidA, infoA.Path))
                {
                    ScriptedImporterArtifactCache.RecordUnhandledException();
                    ScriptedImporterArtifactCache.TrySave(infoA, typeof(CountingScriptedImporter), impA, fileB, scope.Recorder);
                }
                Assert.False(ScriptedImporterArtifactCache.TryLoad(infoA, typeof(CountingScriptedImporter), out _));

                // Same invariant for VFX: dirty skip and repeated TryLoad keep the guard active until overwrite.
                VisualEffectCompiledCache.Enabled = false;
                Assert.False(VisualEffectCompiledCache.TryLoad(infoVfx, out _));
                VisualEffectCompiledCache.Enabled = true;
                Assert.False(VisualEffectCompiledCache.TryLoad(infoVfx, out _));
                Assert.False(VisualEffectCompiledCache.TryLoad(infoVfx, out _));
                EditorUtility.SetDirty(vfxRes);
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidVfx, infoVfx.Path))
                    VisualEffectCompiledCache.TrySave(infoVfx, vfxRes, vfxAsset, vfxFile, scope.Recorder);
                EditorUtility.ClearDirty(vfxRes);
                Assert.False(VisualEffectCompiledCache.TryLoad(infoVfx, out _));

                // Once a clean TrySave overwrites the cache file, the guard clears and warm hits resume.
                var refreshedA = ImportOrLoadCached(infoA, impA);
                Assert.Equal(2, impA.ImportCount);
                Assert.Equal("import-2", Assert.IsType<TextAsset>(refreshedA.MainObject).text);
                var warmA = ImportOrLoadCached(infoA, impA);
                Assert.Equal(2, impA.ImportCount);
                Assert.Equal("import-2", Assert.IsType<TextAsset>(warmA.MainObject).text);

                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidVfx, infoVfx.Path))
                    VisualEffectCompiledCache.TrySave(infoVfx, vfxRes, vfxAsset, vfxFile, scope.Recorder);
                Assert.True(VisualEffectCompiledCache.TryLoad(infoVfx, out var hitVfx2));
                TrackAll(hitVfx2);

                // Also verify recovery via deletion once the simulated lock clears:
                // failed delete sets guard -> clearing DeleteFileForTests -> InvalidateAsset/Invalidate deletes file & clears guard.
                Assert.False(ScriptedImporterArtifactCache.InvalidateAsset(guidA));
                Assert.False(VisualEffectCompiledCache.Invalidate(guidVfx));
                Assert.False(ScriptedImporterArtifactCache.TryLoad(infoA, typeof(CountingScriptedImporter), out _));
                Assert.False(VisualEffectCompiledCache.TryLoad(infoVfx, out _));

                ScriptedImporterArtifactCache.DeleteFileForTests = null;
                VisualEffectCompiledCache.DeleteFileForTests = null;
                Assert.True(ScriptedImporterArtifactCache.InvalidateAsset(guidA));
                Assert.True(VisualEffectCompiledCache.Invalidate(guidVfx));
                Assert.False(File.Exists(cachePathA));
                Assert.False(File.Exists(VisualEffectCompiledCache.CacheFilePath(guidVfx)));
            }
            finally
            {
                ScriptedImporterArtifactCache.DeleteFileForTests = null;
                VisualEffectCompiledCache.DeleteFileForTests = null;
                VisualEffectResource.onCompileResource = prevCompileHook;
            }
        }

        [Fact]
        public void SpeedTree8WindAssetSkipsCachingSafelyWhileSpeedTree9WindAssetRoundTrips()
        {
            const string guidSt8 = "d000000000000000000000000000000b";
            const string guidSt9 = "d000000000000000000000000000000c";
            var infoSt8 = CreateAssetOnDisk("Assets/Wind8.siactest", guidSt8, "st8");
            var infoSt9 = CreateAssetOnDisk("Assets/Wind9.siactest", guidSt9, "st9");

            // SpeedTreeWindConfig8 is a managed class and must never be memcpy'd or cached as raw bytes.
            var wind8 = Track(new SpeedTreeWindAsset(new SpeedTreeWindConfig8 { GlobalHeight = 12.5f }) { name = "Wind8", IsPersistentAsset = true });
            var file8 = new LoadedFile { Guid = guidSt8, Path = infoSt8.Path, MainObject = wind8 };
            file8.Objects[1] = wind8;
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidSt8, infoSt8.Path))
                ScriptedImporterArtifactCache.TrySave(infoSt8, typeof(TestImporterV1), null, file8, scope.Recorder);
            Assert.False(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guidSt8)));
            Assert.False(ScriptedImporterArtifactCache.TryLoad(infoSt8, typeof(TestImporterV1), out _));

            // SpeedTreeWindConfig9 is an unmanaged struct and round-trips cleanly.
            var cfg9 = new SpeedTreeWindConfig9 { strengthResponse = 2.25f, directionResponse = 1.75f };
            var wind9 = Track(new SpeedTreeWindAsset(2, cfg9) { name = "Wind9", IsPersistentAsset = true });
            var file9 = new LoadedFile { Guid = guidSt9, Path = infoSt9.Path, MainObject = wind9 };
            file9.Objects[1] = wind9;
            using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidSt9, infoSt9.Path))
                ScriptedImporterArtifactCache.TrySave(infoSt9, typeof(TestImporterV1), null, file9, scope.Recorder);
            Assert.True(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guidSt9)));
            Assert.True(ScriptedImporterArtifactCache.TryLoad(infoSt9, typeof(TestImporterV1), out var loaded9));
            TrackAll(loaded9);
            var restored9 = Assert.IsType<SpeedTreeWindAsset>(loaded9.MainObject);
            Assert.False(restored9.IsSpeedTree8);
            Assert.Equal(2.25f, restored9.Config.strengthResponse);
            Assert.Equal(1.75f, restored9.Config.directionResponse);
        }

        [Fact]
        public void ReimportInPlaceInvalidatesLoadedTargetCacheWithoutInvalidatingUnrelatedAsset()
        {
            const string guidLoaded = "d0000000000000000000000000000009";
            const string guidOther = "d000000000000000000000000000000a";
            const string pathLoaded = "Assets/LoadedInPlace.siaccount";
            const string pathOther = "Assets/OtherCached.siaccount";

            var infoLoaded = CreateAssetOnDisk(pathLoaded, guidLoaded, "loaded-src");
            var infoOther = CreateAssetOnDisk(pathOther, guidOther, "other-src");

            CountingScriptedImporter impLoaded, impOther;
            using (ObjectRegistry.AsAssets())
            {
                impLoaded = (CountingScriptedImporter)ObjectConstruction.CreateWithBacking(typeof(CountingScriptedImporter));
                impOther = (CountingScriptedImporter)ObjectConstruction.CreateWithBacking(typeof(CountingScriptedImporter));
            }
            Track(impLoaded);
            Track(impOther);
            impLoaded.m_AssetPath = pathLoaded;
            impOther.m_AssetPath = pathOther;

            try
            {
                var firstLoaded = ImportOrLoadCached(infoLoaded, impLoaded);
                ImportOrLoadCached(infoOther, impOther);
                var loadedMain = Assert.IsType<TextAsset>(firstLoaded.MainObject);
                AssetDatabaseRuntime.Adopt(guidLoaded, pathLoaded, loadedMain, 49000001);
                // Adopt invalidates; re-populate disk cache to model an already-loaded cached scripted asset.
                using (var scope = ScriptedImporterArtifactCache.BeginRecording(guidLoaded, pathLoaded))
                    ScriptedImporterArtifactCache.TrySave(infoLoaded, typeof(CountingScriptedImporter), impLoaded, firstLoaded, scope.Recorder);
                Assert.True(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guidLoaded)));

                // Calling ReimportInPlace on the loaded asset invalidates its persisted cache (even when
                // Native.IsReady is false so ReadFileAgain returns null) while keeping Other's cache intact.
                AssetDatabaseRuntime.ReimportInPlace(guidLoaded, changed: false);
                Assert.False(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guidLoaded)));
                Assert.True(File.Exists(ScriptedImporterArtifactCache.CacheFilePath(guidOther)));

                var secondLoaded = ImportOrLoadCached(infoLoaded, impLoaded);
                Assert.Equal(2, impLoaded.ImportCount);
                Assert.Equal("import-2", Assert.IsType<TextAsset>(secondLoaded.MainObject).text);

                int hitsBeforeOther = ScriptedImporterArtifactCache.Hits;
                var cachedOther = ImportOrLoadCached(infoOther, impOther);
                Assert.Equal(1, impOther.ImportCount);
                Assert.Equal(hitsBeforeOther + 1, ScriptedImporterArtifactCache.Hits);
                Assert.Equal("import-1", Assert.IsType<TextAsset>(cachedOther.MainObject).text);
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(guidLoaded);
                AssetDatabaseRuntime.Invalidate(guidOther);
            }
        }

        [Fact]
        public void StableFileHashMemoCachesOldFilesInvalidatesOnEditAndClearsOnSessionReset()
        {
            string path = Path.Combine(m_AssetsDir, "HashMemoTarget.txt");
            File.WriteAllText(path, "v1-payload");
            // Backdate mtime by 10 seconds so the file qualifies as stable for session memoization.
            var oldTime = DateTime.UtcNow.AddSeconds(-10);
            File.SetLastWriteTimeUtc(path, oldTime);

            ScriptedImporterArtifactCache.ClearSessionMemo();
            string h1 = ScriptedImporterArtifactCache.HashFile(path, null);
            string h2 = ScriptedImporterArtifactCache.HashFile(path, null);
            Assert.False(string.IsNullOrEmpty(h1));
            Assert.Equal(h1, h2);

            // Control 1: editing content + mtime invalidates the memoized hash immediately.
            File.WriteAllText(path, "v2-payload-changed");
            File.SetLastWriteTimeUtc(path, oldTime.AddSeconds(3));
            string h3 = ScriptedImporterArtifactCache.HashFile(path, null);
            Assert.NotEqual(h1, h3);

            // Control 2: ClearSessionMemo clears cached entries and recomputes cleanly.
            ScriptedImporterArtifactCache.ClearSessionMemo();
            string h4 = ScriptedImporterArtifactCache.HashFile(path, null);
            Assert.Equal(h3, h4);
        }

        [Fact]
        public void CompositeKeyInvalidatesWhenCodecPayloadVersionChanges()
        {
            string assetPath = Path.Combine(m_AssetsDir, "PayloadVerTarget.custom");
            File.WriteAllText(assetPath, "hello");
            File.WriteAllText(assetPath + ".meta", "fileFormatVersion: 2\nguid: 11223344556677889900aabbccddeeff\n");
            var info = new AssetDatabaseRuntime.AssetInfo
            {
                Guid = "11223344556677889900aabbccddeeff",
                Path = "Assets/PayloadVerTarget.custom",
                File = assetPath,
                Importer = "ScriptedImporter",
            };

            string kDefault = ScriptedImporterArtifactCache.ComputeCompositeKey(info, typeof(TestImporterV1), new Dictionary<string, string>());
            string kExplicit = ScriptedImporterArtifactCache.ComputeCompositeKey(info, typeof(TestImporterV1), new Dictionary<string, string>(), ScriptedArtifactObjectCodec.PayloadVersion);
            string kBumped = ScriptedImporterArtifactCache.ComputeCompositeKey(info, typeof(TestImporterV1), new Dictionary<string, string>(), ScriptedArtifactObjectCodec.PayloadVersion + 1);

            Assert.False(string.IsNullOrEmpty(kDefault));
            Assert.Equal(kDefault, kExplicit);
            Assert.NotEqual(kDefault, kBumped);

            string vfxDefault = VisualEffectCompiledCache.ComputeCompositeKey(info, new Dictionary<string, string>());
            string vfxBumped = VisualEffectCompiledCache.ComputeCompositeKey(info, new Dictionary<string, string>(), ScriptedArtifactObjectCodec.PayloadVersion + 1);
            Assert.False(string.IsNullOrEmpty(vfxDefault));
            Assert.NotEqual(vfxDefault, vfxBumped);
        }
    }
}
