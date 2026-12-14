#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Unbound.Editor;
using Unbound.Host;
using Unbound.Runtime;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    public sealed class E012TestShaderGUI : ShaderGUI
    {
        // Overload ensures MaterialEditor dispatch uses parameter-typed MethodInfo lookup (no AmbiguousMatchException).
        public void OnGUI(string unusedHelper) { }

        public override void OnGUI(MaterialEditor materialEditor, MaterialProperty[] properties)
        {
            var color = FindProperty("_Color", properties);
            var gloss = FindProperty("_Glossiness", properties);
            color.colorValue = EditorGUILayout.ColorField("Albedo", color.colorValue);
            gloss.floatValue = EditorGUILayout.Slider("Smoothness", gloss.floatValue, 0f, 1f);
        }
    }

    [Collection("Frames")]
    public class EditorGuiE012Tests : IDisposable
    {
        const uint MagicOpReq = 0x31514255;     // "UBQ1"
        const uint MagicOpResp = 0x31524255;    // "UBR1"
        const uint MagicImporter = 0x31494255;  // "UBI1"
        const uint MagicGuiStream = 0x31474255; // "UBG1"

        const int OpImporterGet = 91;
        const int OpImporterApply = 92;
        const int OpShaderListGet = 93;
        const int OpMaterialSetShader = 94;
        const int OpAssetPreviewUpdate = 95;
        const int OpAudioPreviewWaveform = 96;
        const int OpAudioPreviewPlayStop = 97;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly string m_Project = Path.Combine(Path.GetTempPath(), "unbound-e012-" + Guid.NewGuid().ToString("N"));
        readonly string m_PrevProject = ProjectInfo.ProjectPath;
        readonly bool m_PrevPlaying = EditorSession.IsPlaying;
        readonly List<LoadedFile> m_LoadedFiles = new();
        readonly List<Object> m_CreatedObjects = new();
        readonly List<string> m_CreatedAssetPaths = new();
        readonly List<string> m_EvictImporterPaths = new();

        public EditorGuiE012Tests()
        {
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets"));
            ProjectInfo.ProjectPath = m_Project;
            EditorSession.IsPlaying = false;
            AssetDatabase.Refresh();
        }

        public void Dispose()
        {
            EditorGuiNativeBridge.DisposeAssetPreviewResourcesForTests();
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
                try { AssetDatabase.DeleteAsset(p); } catch { }
                if (!string.IsNullOrEmpty(g))
                {
                    AssetDatabase.RemoveCreatedForDomainReload(g);
                    AssetDatabaseRuntime.Invalidate(g);
                }
            }
            for (int i = 0; i < m_EvictImporterPaths.Count; i++)
                AssetImporter.Evict(m_EvictImporterPaths[i]);
            for (int i = m_CreatedObjects.Count - 1; i >= 0; i--)
            {
                var obj = m_CreatedObjects[i];
                if (obj != null && !obj.m_Destroyed)
                {
                    EditorUtility.ClearDirty(obj);
                    Object.DestroyImmediate(obj, allowDestroyingAssets: true);
                }
            }
            for (int i = 0; i < m_LoadedFiles.Count; i++)
                AssetDatabaseRuntime.Invalidate(m_LoadedFiles[i].Guid);
            ProjectInfo.ProjectPath = m_PrevProject;
            EditorSession.IsPlaying = m_PrevPlaying;
            try { Directory.Delete(m_Project, recursive: true); } catch { }
            m_Release.Dispose();
        }

        static byte[] BuildReq(Action<BinaryWriter> write)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                write(w);
            }
            return ms.ToArray();
        }

        static void WriteUtf8(BinaryWriter w, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            w.Write((uint)bytes.Length);
            w.Write(bytes);
        }

        static string ReadUtf8(BinaryReader r)
        {
            uint len = r.ReadUInt32();
            return Encoding.UTF8.GetString(r.ReadBytes((int)len));
        }

        static void AssertUbi1Magic(byte[] bytes)
        {
            uint magic = BitConverter.ToUInt32(bytes, 0);
            if (magic == MagicOpResp && bytes.Length > 5 && bytes[4] == 1)
            {
                using var er = new BinaryReader(new MemoryStream(bytes, 5, bytes.Length - 5), Encoding.UTF8);
                string code = ReadUtf8(er);
                string msg = ReadUtf8(er);
                Assert.Fail($"Expected UBI1 response, got UBR1 error [{code}]: {msg}");
            }
            Assert.Equal(MagicImporter, magic);
        }

        [Fact]
        public void TextureImporter_Ubi1_PlatformOverrides_RoundTripToMetaAndReimport()
        {
            const string texPath = "Assets/TestTex.png";
            string guid = Guid.NewGuid().ToString("N");
            string texSection =
                "TextureImporter:\n" +
                "  serializedVersion: 13\n" +
                "  mipmaps:\n" +
                "    mipMapMode: 0\n" +
                "    enableMipMap: 1\n" +
                "    sRGBTexture: 1\n" +
                "  textureSettings:\n" +
                "    serializedVersion: 2\n" +
                "    filterMode: 1\n" +
                "    aniso: 1\n" +
                "    mipBias: 0\n" +
                "    wrapU: 0\n" +
                "    wrapV: 0\n" +
                "    wrapW: 0\n" +
                "  isReadable: 0\n" +
                "  alphaUsage: 1\n" +
                "  alphaIsTransparency: 0\n" +
                "  textureType: 0\n" +
                "  textureShape: 1\n" +
                "  platformSettings:\n" +
                "  - serializedVersion: 4\n" +
                "    buildTarget: DefaultTexturePlatform\n" +
                "    maxTextureSize: 2048\n" +
                "    resizeAlgorithm: 0\n" +
                "    textureFormat: -1\n" +
                "    textureCompression: 1\n" +
                "    compressionQuality: 50\n" +
                "    crunchedCompression: 0\n" +
                "    overridden: 0\n";

            File.WriteAllBytes(Path.Combine(m_Project, texPath), Array.Empty<byte>());
            File.WriteAllText(Path.Combine(m_Project, texPath + ".meta"), $"fileFormatVersion: 2\nguid: {guid}\n" + texSection);
            AssetDatabase.Refresh();
            var regImp = (TextureImporter)AssetImporter.FromMeta(texPath, guid, "TextureImporter", TestYaml.DocumentBody(texSection));
            AssetImporter.RegisterForTest(texPath, regImp);
            m_EvictImporterPaths.Add(texPath);

            // 1. Read UBI1 via ImporterGet
            var getBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpImporterGet, BuildReq(w => WriteUtf8(w, texPath)));
            using var ms = new MemoryStream(getBytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicImporter, r.ReadUInt32());
            Assert.Equal((byte)0, r.ReadByte());
            Assert.Equal(texPath, ReadUtf8(r));
            Assert.Contains("TextureImporter", ReadUtf8(r));
            Assert.Equal(guid, ReadUtf8(r));
            _ = r.ReadInt32();
            Assert.Equal((byte)1, r.ReadByte()); // ImporterKindTexture

            int texType = r.ReadInt32();
            int texShape = r.ReadInt32();
            byte flags = r.ReadByte();
            int alphaSrc = r.ReadInt32();
            int npot = r.ReadInt32();
            _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadInt32();
            _ = r.ReadInt32(); _ = r.ReadInt32();
            float mipBias = r.ReadSingle();
            float heightScale = r.ReadSingle();
            _ = r.ReadInt32(); _ = r.ReadSingle();
            int spriteMesh = r.ReadInt32();
            uint spriteExtrude = r.ReadUInt32();
            float pX = r.ReadSingle(), pY = r.ReadSingle();
            float bX = r.ReadSingle(), bY = r.ReadSingle(), bZ = r.ReadSingle(), bW = r.ReadSingle();
            uint srcW = r.ReadUInt32(), srcH = r.ReadUInt32();
            uint platCount = r.ReadUInt32();
            Assert.Equal(5u, platCount);

            var plats = new List<(string name, bool ov, int maxSz, int resize, int fmt, int comp, int qual, bool crunch)>();
            for (uint i = 0; i < platCount; i++)
                plats.Add((ReadUtf8(r), r.ReadByte() != 0, r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadByte() != 0));
            Assert.Equal("DefaultTexturePlatform", plats[0].name);
            Assert.Equal(2048, plats[0].maxSz);

            // 2. Mutate TextureType -> Sprite, Read/Write -> true, Android platform override -> 512 / ASTC_4x4 and Apply via UBI1
            using var applyMs = new MemoryStream();
            using (var w = new BinaryWriter(applyMs, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicImporter);
                w.Write((byte)0); // Apply
                WriteUtf8(w, texPath);
                WriteUtf8(w, "UnityEditor.TextureImporter");
                WriteUtf8(w, guid);
                w.Write(0);
                w.Write((byte)1); // Texture
                w.Write((int)TextureImporterType.Sprite);
                w.Write(texShape);
                // Set alphaIsTransparency, isReadable, streamingMipmaps, flipGreenChannel; clear spriteGenerateFallbackPhysicsShape.
                byte newFlags = (byte)((flags | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 6)) & ~(1 << 7));
                w.Write(newFlags);
                w.Write(alphaSrc);
                w.Write(npot);
                w.Write((int)TextureWrapMode.Clamp);
                w.Write((int)TextureWrapMode.Clamp);
                w.Write((int)TextureWrapMode.Clamp);
                w.Write((int)FilterMode.Point);
                w.Write(4);
                w.Write(-0.5f); // mipMapBias
                w.Write(0.75f); // heightmapScale
                w.Write((int)SpriteImportMode.Single);
                w.Write(64f);
                w.Write(spriteMesh);
                w.Write(4u); // spriteExtrude
                w.Write(pX); w.Write(pY);
                w.Write(bX); w.Write(bY); w.Write(bZ); w.Write(bW);
                w.Write(srcW); w.Write(srcH);
                w.Write((uint)plats.Count);
                for (int i = 0; i < plats.Count; i++)
                {
                    var p = plats[i];
                    if (p.name == "Android")
                    {
                        p.ov = true;
                        p.maxSz = 512;
                        p.fmt = (int)TextureImporterFormat.ASTC_4x4;
                        p.qual = 85;
                    }
                    WriteUtf8(w, p.name);
                    w.Write(p.ov ? (byte)1 : (byte)0);
                    w.Write(p.maxSz);
                    w.Write(p.resize);
                    w.Write(p.fmt);
                    w.Write(p.comp);
                    w.Write(p.qual);
                    w.Write(p.crunch ? (byte)1 : (byte)0);
                }
            }

            var appliedBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpImporterApply, applyMs.ToArray());
            AssertUbi1Magic(appliedBytes);
            using var vr = new BinaryReader(new MemoryStream(appliedBytes), Encoding.UTF8);
            Assert.Equal(MagicImporter, vr.ReadUInt32());

            // 3. Verify Unity .meta persisted changes & TextureImporter reflects them cleanly!
            var ti = Assert.IsType<TextureImporter>(AssetImporter.GetAtPath(texPath));
            Assert.Equal(TextureImporterType.Sprite, ti.textureType);
            Assert.True(ti.isReadable);
            Assert.True(ti.streamingMipmaps);
            Assert.Equal(FilterMode.Point, ti.filterMode);
            Assert.Equal(-0.5f, ti.mipMapBias, 3);
            Assert.Equal(64f, ti.spritePixelsPerUnit);
            var readSettings = new TextureImporterSettings();
            ti.ReadTextureSettings(readSettings);
            Assert.True(readSettings.streamingMipmaps);
            Assert.Equal(-0.5f, readSettings.mipmapBias, 3);
            Assert.Equal(0.75f, readSettings.heightmapScale, 3);
            Assert.True(readSettings.flipGreenChannel);
            Assert.Equal(4u, readSettings.spriteExtrude);
            Assert.False(readSettings.spriteGenerateFallbackPhysicsShape);
            var androidPs = ti.GetPlatformTextureSettings("Android");
            Assert.True(androidPs.overridden);
            Assert.Equal(512, androidPs.maxTextureSize);
            Assert.Equal(TextureImporterFormat.ASTC_4x4, androidPs.format);

            string metaYaml = File.ReadAllText(Path.Combine(m_Project, texPath + ".meta"));
            Assert.Contains("buildTarget: Android", metaYaml);
            Assert.Contains("maxTextureSize: 512", metaYaml);
        }

        [Fact]
        public void ModelImporter_Ubi1_ApplyAndExtractMaterials()
        {
            const string modelPath = "Assets/Prop.fbx";
            string guid = Guid.NewGuid().ToString("N");
            string modelSection =
                "ModelImporter:\n" +
                "  serializedVersion: 22200\n" +
                "  meshes:\n" +
                "    globalScale: 1\n" +
                "    isReadable: 0\n" +
                "    addColliders: 0\n" +
                "  importAnimation: 1\n" +
                "  animationType: 2\n" +
                "  materials:\n" +
                "    materialImportMode: 2\n" +
                "    materialLocation: 1\n";

            File.WriteAllText(Path.Combine(m_Project, modelPath), "synthetic-model");
            File.WriteAllText(Path.Combine(m_Project, modelPath + ".meta"), $"fileFormatVersion: 2\nguid: {guid}\n" + modelSection);

            var shader = ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/E012ModelMat\" { Properties { _Color (\"Color\", Color) = (1,1,1,1) } SubShader { Pass {} } }",
                false);
            m_CreatedObjects.Add(shader);

            // Register an embedded Material sub-asset inside Prop.fbx so Extract Materials can extract it!
            var loaded = new LoadedFile { Path = modelPath, Guid = guid };
            using (ObjectRegistry.AsAssets())
            {
                var root = new GameObject("PropRoot", bare: true) { IsPersistentAsset = true };
                var mat = new Material(shader) { name = "PropWood", IsPersistentAsset = true };
                loaded.MainObject = root;
                loaded.Objects[100000] = root;
                loaded.Objects[2100000] = mat;
                m_CreatedObjects.Add(root);
                m_CreatedObjects.Add(mat);
            }
            AssetDatabaseRuntime.AddLoaded(loaded);
            m_LoadedFiles.Add(loaded);
            AssetDatabase.Refresh();
            var regModel = (ModelImporter)AssetImporter.FromMeta(modelPath, guid, "ModelImporter", TestYaml.DocumentBody(modelSection));
            AssetImporter.RegisterForTest(modelPath, regModel);
            m_EvictImporterPaths.Add(modelPath);

            // 1. Read UBI1 via ImporterGet
            var getBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpImporterGet, BuildReq(w => WriteUtf8(w, modelPath)));
            using var r = new BinaryReader(new MemoryStream(getBytes), Encoding.UTF8);
            Assert.Equal(MagicImporter, r.ReadUInt32());
            Assert.Equal((byte)0, r.ReadByte());
            Assert.Equal(modelPath, ReadUtf8(r));
            Assert.Contains("ModelImporter", ReadUtf8(r));
            Assert.Equal(guid, ReadUtf8(r));
            _ = r.ReadInt32();
            Assert.Equal((byte)2, r.ReadByte()); // ImporterKindModel

            // 2. Apply modified 4-tab settings via UBI1
            using var applyMs = new MemoryStream();
            using (var w = new BinaryWriter(applyMs, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicImporter);
                w.Write((byte)0); // Apply
                WriteUtf8(w, modelPath);
                WriteUtf8(w, "UnityEditor.ModelImporter");
                WriteUtf8(w, guid);
                w.Write(0);
                w.Write((byte)2); // Model
                w.Write(2.5f); // globalScale
                uint flags = (1u << 0) | (1u << 7) | (1u << 8) | (1u << 13);
                w.Write(flags);
                w.Write((int)ModelImporterMeshCompression.Medium);
                w.Write((int)ModelImporterIndexFormat.UInt32);
                w.Write((int)ModelImporterNormals.Calculate);
                w.Write((int)ModelImporterTangents.CalculateMikk);
                w.Write(45f);
                w.Write((int)ModelImporterAnimationType.Human);
                w.Write((int)ModelImporterAvatarSetup.CreateFromThisModel);
                w.Write((int)ModelImporterSkinWeights.Custom);
                w.Write(6);
                w.Write((int)ModelImporterAnimationCompression.Optimal);
                w.Write(0u); // clips
                w.Write((int)ModelImporterMaterialImportMode.ImportViaMaterialDescription);
                w.Write((int)ModelImporterMaterialLocation.InPrefab);
                w.Write((int)ModelImporterMaterialName.BasedOnMaterialName);
                w.Write((int)ModelImporterMaterialSearch.Local);
                w.Write(0u); // embedded mats
                WriteUtf8(w, "Assets/ExtractedMats");
            }
            var applied = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpImporterApply, applyMs.ToArray());
            Assert.Equal(MagicImporter, BitConverter.ToUInt32(applied, 0));

            var mi = Assert.IsType<ModelImporter>(AssetImporter.GetAtPath(modelPath));
            Assert.Equal(2.5f, mi.globalScale);
            Assert.True(mi.isReadable);
            Assert.True(mi.addCollider);
            Assert.Equal(ModelImporterAnimationType.Human, mi.animationType);
            Assert.Equal(ModelImporterMeshCompression.Medium, mi.meshCompression);

            // 3. Re-register synthetic embedded sub-asset after SaveAndReimport invalidated the in-memory mock,
            //    ensure destination folder exists in this offline test project, then run Action = 1 (ExtractMaterials).
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets/ExtractedMats"));
            AssetDatabaseRuntime.AddLoaded(loaded);
            var extractPayload = applyMs.ToArray();
            extractPayload[4] = 1; // ImporterActionExtractMaterials
            var extracted = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpImporterApply, extractPayload);
            AssertUbi1Magic(extracted);
            Assert.True(File.Exists(Path.Combine(m_Project, "Assets/ExtractedMats/PropWood.mat")));
        }

        [Fact]
        public void AudioImporter_Ubi1_ApplyAndPlatformOverrideRoundTrip()
        {
            const string audioPath = "Assets/Beep.wav";
            string guid = Guid.NewGuid().ToString("N");
            string audioSection =
                "AudioImporter:\n" +
                "  serializedVersion: 8\n" +
                "  forceToMono: 0\n" +
                "  normalize: 1\n" +
                "  loadInBackground: 0\n" +
                "  ambisonic: 0\n" +
                "  defaultSettings:\n" +
                "    loadType: 0\n" +
                "    sampleRateSetting: 0\n" +
                "    sampleRateOverride: 44100\n" +
                "    compressionFormat: 1\n" +
                "    quality: 1\n" +
                "    conversionMode: 0\n" +
                "    preloadAudioData: 1\n";

            File.WriteAllBytes(Path.Combine(m_Project, audioPath), Array.Empty<byte>());
            File.WriteAllText(Path.Combine(m_Project, audioPath + ".meta"), $"fileFormatVersion: 2\nguid: {guid}\n" + audioSection);
            AssetDatabase.Refresh();
            var regAudio = (AudioImporter)AssetImporter.FromMeta(audioPath, guid, "AudioImporter", TestYaml.DocumentBody(audioSection));
            AssetImporter.RegisterForTest(audioPath, regAudio);
            m_EvictImporterPaths.Add(audioPath);

            using var applyMs = new MemoryStream();
            using (var w = new BinaryWriter(applyMs, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicImporter);
                w.Write((byte)0); // Apply
                WriteUtf8(w, audioPath);
                WriteUtf8(w, "UnityEditor.AudioImporter");
                WriteUtf8(w, guid);
                w.Write(0);
                w.Write((byte)3); // Audio
                w.Write((byte)((1 << 0) | (1 << 2))); // forceToMono=1, normalize=0, loadInBackground=1
                w.Write(0f); w.Write(0); w.Write(0); w.Write(0);
                w.Write(2u); // Default + Android
                WriteUtf8(w, "Default");
                w.Write((byte)0);
                w.Write((int)AudioClipLoadType.CompressedInMemory);
                w.Write((byte)1);
                w.Write((int)AudioCompressionFormat.Vorbis);
                w.Write(0.65f);
                w.Write((int)AudioSampleRateSetting.OverrideSampleRate);
                w.Write(22050u);
                WriteUtf8(w, "Android");
                w.Write((byte)1);
                w.Write((int)AudioClipLoadType.Streaming);
                w.Write((byte)0);
                w.Write((int)AudioCompressionFormat.ADPCM);
                w.Write(0.5f);
                w.Write((int)AudioSampleRateSetting.PreserveSampleRate);
                w.Write(44100u);
            }
            var res = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpImporterApply, applyMs.ToArray());
            Assert.Equal(MagicImporter, BitConverter.ToUInt32(res, 0));

            var ai = Assert.IsType<AudioImporter>(AssetImporter.GetAtPath(audioPath));
            Assert.True(ai.forceToMono);
            Assert.True(ai.loadInBackground);
            Assert.Equal(AudioClipLoadType.CompressedInMemory, ai.defaultSampleSettings.loadType);
            Assert.True(ai.ContainsSampleSettingsOverride("Android"));
            Assert.Equal(AudioClipLoadType.Streaming, ai.GetOverrideSampleSettings("Android").loadType);
        }

        static IDisposable WithTestAssemblyRegistered()
        {
            var asmField = typeof(GameDomain).GetField("s_Assemblies", BindingFlags.Static | BindingFlags.NonPublic)!;
            var genField = typeof(GameDomain).GetField("s_Generation", BindingFlags.Static | BindingFlags.NonPublic)!;
            var assemblies = (List<Assembly>)asmField.GetValue(null)!;
            var original = assemblies.ToArray();
            int oldGen = (int)genField.GetValue(null)!;

            if (!assemblies.Contains(typeof(E012TestShaderGUI).Assembly))
                assemblies.Add(typeof(E012TestShaderGUI).Assembly);
            genField.SetValue(null, oldGen + 1);
            CustomEditorAttributes.Rebuild();
            TypeCache.Clear();

            return new RestoreScope(() =>
            {
                assemblies.Clear();
                assemblies.AddRange(original);
                genField.SetValue(null, oldGen);
                CustomEditorAttributes.Rebuild();
                TypeCache.Clear();
            });
        }

        sealed class RestoreScope : IDisposable
        {
            readonly Action m_OnDispose;
            public RestoreScope(Action onDispose) => m_OnDispose = onDispose;
            public void Dispose() => m_OnDispose();
        }

        [Fact]
        public void MaterialEditor_CustomShaderGUI_StreamAndSetShader_WorkOverBinaryFfi()
        {
            using var _reg = WithTestAssemblyRegistered();
            const string matPath = "Assets/TestMetal.mat";
            var stdShader = ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/E012Standard\" {\n" +
                "  Properties {\n" +
                "    _Color (\"Albedo\", Color) = (1,0.5,0.25,1)\n" +
                "    _Glossiness (\"Smoothness\", Range(0,1)) = 0.5\n" +
                "  }\n" +
                "  SubShader { Pass {} }\n" +
                "  CustomEditor \"UnityEngine.Tests.E012TestShaderGUI\"\n" +
                "}",
                false);
            var unlitShader = ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/E012Unlit\" {\n" +
                "  Properties { _Color (\"Color\", Color) = (1,1,1,1) }\n" +
                "  SubShader { Pass {} }\n" +
                "}",
                false);
            m_CreatedObjects.Add(stdShader);
            m_CreatedObjects.Add(unlitShader);

            var mat = new Material(stdShader) { name = "TestMetal" };
            AssetDatabase.CreateAsset(mat, matPath);
            m_CreatedAssetPaths.Add(matPath);
            AssetDatabase.SaveAssets();
            m_CreatedObjects.Add(mat);

            // 1. Verify MaterialEditor / custom ShaderGUI emits non-empty UBG1 stream with zero errors
            var guiBytes = EditorGuiNativeBridge.ReadInspectorCustomGuiBytesForTests(mat.GetInstanceID());
            Assert.True(guiBytes.Length > 8, "MaterialEditor should emit a UBG1 stream");
            using (var r = new BinaryReader(new MemoryStream(guiBytes), Encoding.UTF8))
            {
                Assert.Equal(MagicGuiStream, r.ReadUInt32());
                Assert.Equal((byte)1, r.ReadByte()); // hasCustomEditor
                string editorType = ReadUtf8(r);
                Assert.Contains("E012TestShaderGUI", editorType);
                _ = ReadUtf8(r); // title
                string err = ReadUtf8(r);
                Assert.Equal("", err);
                uint cmdCount = r.ReadUInt32();
                Assert.True(cmdCount >= 2, $"Custom ShaderGUI must emit Color + Slider commands (got {cmdCount})");
            }

            // 2. Verify ShaderListGet returns available shaders
            var listBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpShaderListGet);
            Assert.Equal(MagicOpResp, BitConverter.ToUInt32(listBytes, 0));
            Assert.Equal((byte)0, listBytes[4]); // status = Ok

            // 3. Verify MaterialSetShader switches shader cleanly
            var setBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpMaterialSetShader,
                BuildReq(w => { WriteUtf8(w, matPath); WriteUtf8(w, "Tests/E012Unlit"); }));
            Assert.Equal(MagicOpResp, BitConverter.ToUInt32(setBytes, 0));
            Assert.Equal((byte)0, setBytes[4]);
            var reloaded = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            Assert.NotNull(reloaded);
            Assert.Equal("Tests/E012Unlit", reloaded!.shader.name);
        }

        [Fact]
        public void Asmdef_Ubi1_RoundTripPersistsStructuredFields()
        {
            const string asmPath = "Assets/GameLogic.asmdef";
            string guid = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(m_Project, asmPath), "{\n  \"name\": \"GameLogic\",\n  \"autoReferenced\": true\n}\n");
            File.WriteAllText(Path.Combine(m_Project, asmPath + ".meta"), $"fileFormatVersion: 2\nguid: {guid}\nAssemblyDefinitionImporter:\n");
            AssetDatabase.Refresh();

            using var applyMs = new MemoryStream();
            using (var w = new BinaryWriter(applyMs, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicImporter);
                w.Write((byte)0);
                WriteUtf8(w, asmPath);
                WriteUtf8(w, "UnityEditorInternal.AssemblyDefinitionImporter");
                WriteUtf8(w, guid);
                w.Write(0);
                w.Write((byte)5); // Asmdef
                WriteUtf8(w, "GameLogic.Core");
                WriteUtf8(w, "MyGame.Core");
                w.Write(1u); WriteUtf8(w, "Unity.TextMeshPro");
                w.Write(1u); WriteUtf8(w, "Editor");
                w.Write(0u); // excludePlatforms
                w.Write((byte)((1 << 0) | (1 << 2))); // allowUnsafe | autoReferenced
                w.Write(1u); WriteUtf8(w, "UNITY_6000_0_OR_NEWER");
                w.Write(0u); // precompiled
            }

            var res = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpImporterApply, applyMs.ToArray());
            using var r = new BinaryReader(new MemoryStream(res), Encoding.UTF8);
            Assert.Equal(MagicImporter, r.ReadUInt32());
            Assert.Equal((byte)0, r.ReadByte());
            Assert.Equal(asmPath, ReadUtf8(r));
            _ = ReadUtf8(r);
            _ = ReadUtf8(r);
            _ = r.ReadInt32();
            Assert.Equal((byte)5, r.ReadByte());
            Assert.Equal("GameLogic.Core", ReadUtf8(r));
            Assert.Equal("MyGame.Core", ReadUtf8(r));
            Assert.Equal(1u, r.ReadUInt32());
            Assert.Equal("Unity.TextMeshPro", ReadUtf8(r));
            Assert.Equal(1u, r.ReadUInt32());
            Assert.Equal("Editor", ReadUtf8(r));
            Assert.Equal(0u, r.ReadUInt32());
            byte outFlags = r.ReadByte();
            Assert.True((outFlags & (1 << 0)) != 0);
            Assert.True((outFlags & (1 << 2)) != 0);
        }

        [Fact]
        public void AudioPreviewWaveform_And_PlayStop_WorkOverBinaryFfi()
        {
            const string clipPath = "Assets/SineWave.wav";
            string guid = Guid.NewGuid().ToString("N");
            File.WriteAllBytes(Path.Combine(m_Project, clipPath), new byte[128]);
            File.WriteAllText(Path.Combine(m_Project, clipPath + ".meta"), $"fileFormatVersion: 2\nguid: {guid}\nAudioImporter:\n");

            var clip = AudioClip.Create("SineWave", 4410, 1, 44100, false);
            var samples = new float[4410];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = MathF.Sin(2f * MathF.PI * 440f * i / 44100f) * 0.8f;
            clip.SetData(samples, 0);
            clip.IsPersistentAsset = true;
            m_CreatedObjects.Add(clip);

            var loaded = new LoadedFile { Path = clipPath, Guid = guid, MainObject = clip };
            loaded.Objects[8300000] = clip;
            AssetDatabaseRuntime.AddLoaded(loaded);
            m_LoadedFiles.Add(loaded);
            AssetDatabase.Refresh();

            // 1. AudioPreviewWaveform extracts bins over binary FFI
            var waveResp = DecodeUbr1Object(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAudioPreviewWaveform,
                BuildReq(w => { WriteUtf8(w, clipPath); w.Write(64); })));
            Assert.Equal(clipPath, waveResp["path"]);
            Assert.Equal(1L, waveResp["channels"]);
            Assert.Equal(44100L, waveResp["frequency"]);
            var mins = Assert.IsType<List<object?>>(waveResp["mins"]);
            var maxs = Assert.IsType<List<object?>>(waveResp["maxs"]);
            Assert.Equal(64, mins.Count);
            Assert.Equal(64, maxs.Count);
            double minPeak = double.MaxValue, maxPeak = double.MinValue;
            for (int i = 0; i < 64; i++)
            {
                minPeak = Math.Min(minPeak, (double)mins[i]!);
                maxPeak = Math.Max(maxPeak, (double)maxs[i]!);
            }
            Assert.True(minPeak < -0.5, $"Expected negative waveform peak < -0.5, got {minPeak}");
            Assert.True(maxPeak > 0.5, $"Expected positive waveform peak > 0.5, got {maxPeak}");

            // 2. AudioPreviewPlayStop Play -> Stop over binary FFI
            var playResp = DecodeUbr1Object(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAudioPreviewPlayStop,
                BuildReq(w => { w.Write((byte)1); w.Write((byte)1); WriteUtf8(w, clipPath); w.Write((byte)1); })));
            Assert.Equal(clipPath, playResp["path"]);
            Assert.Equal(true, playResp["isPlaying"]);
            Assert.Equal(true, playResp["loop"]);

            var stopResp = DecodeUbr1Object(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAudioPreviewPlayStop,
                BuildReq(w => { w.Write((byte)2); w.Write((byte)0); w.Write((byte)0); })));
            Assert.Equal(false, stopResp["isPlaying"]);
        }

        static Dictionary<string, object?> DecodeUbr1Object(byte[] bytes)
        {
            using var r = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
            Assert.Equal(MagicOpResp, r.ReadUInt32());
            byte status = r.ReadByte();
            if (status != 0)
            {
                string code = ReadUtf8(r);
                string msg = ReadUtf8(r);
                Assert.Fail($"Expected UBR1 Ok, got error [{code}]: {msg}");
            }
            Assert.Equal((byte)1, r.ReadByte()); // hasValue
            return Assert.IsType<Dictionary<string, object?>>(ReadBinVal(r));
        }

        static object? ReadBinVal(BinaryReader r)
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
                    uint count = r.ReadUInt32();
                    var arr = new List<object?>((int)count);
                    for (uint i = 0; i < count; i++) arr.Add(ReadBinVal(r));
                    return arr;
                }
                case 6:
                {
                    uint count = r.ReadUInt32();
                    var obj = new Dictionary<string, object?>((int)count, StringComparer.Ordinal);
                    for (uint i = 0; i < count; i++)
                    {
                        string k = ReadUtf8(r);
                        obj[k] = ReadBinVal(r);
                    }
                    return obj;
                }
                default:
                    throw new InvalidDataException($"Unknown BinVal tag {tag}");
            }
        }

        [ExecuteAlways]
        sealed class PreviewSideEffectProbe : MonoBehaviour
        {
            public static int AwakeCount;
            public static int OnEnableCount;
            public static int OnDestroyCount;
            void Awake() => AwakeCount++;
            void OnEnable() => OnEnableCount++;
            void OnDestroy() => OnDestroyCount++;
        }

        sealed class PlayModeSideEffectProbe : MonoBehaviour
        {
            public static int AwakeCount;
            public static int OnEnableCount;
            void Awake() => AwakeCount++;
            void OnEnable() => OnEnableCount++;
        }

        [Fact]
        public void AssetPreviewUpdate_TextureMaterialAndPrefab_ReturnMetadataWithoutSideEffects()
        {
            // 1. Texture2D preview metadata over exact wire format
            const string texPath = "Assets/PreviewTex.png";
            string texGuid = Guid.NewGuid().ToString("N");
            File.WriteAllBytes(Path.Combine(m_Project, texPath), new byte[64]);
            File.WriteAllText(Path.Combine(m_Project, texPath + ".meta"), $"fileFormatVersion: 2\nguid: {texGuid}\nTextureImporter:\n");

            var tex = new Texture2D(16, 8, TextureFormat.RGBA32, false) { name = "PreviewTex", IsPersistentAsset = true };
            m_CreatedObjects.Add(tex);
            var texLoaded = new LoadedFile { Path = texPath, Guid = texGuid, MainObject = tex };
            texLoaded.Objects[2800000] = tex;
            AssetDatabaseRuntime.AddLoaded(texLoaded);
            m_LoadedFiles.Add(texLoaded);

            // 2. Material preview metadata over exact wire format
            const string matPath = "Assets/PreviewMat.mat";
            var matShader = ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/E012PreviewMat\" { Properties { _Color (\"Color\", Color) = (1,0,0,1) } SubShader { Pass {} } }",
                false);
            m_CreatedObjects.Add(matShader);
            var mat = new Material(matShader) { name = "PreviewMat" };
            AssetDatabase.CreateAsset(mat, matPath);
            m_CreatedAssetPaths.Add(matPath);
            AssetDatabase.SaveAssets();
            m_CreatedObjects.Add(mat);

            // 3. Prefab preview with MonoBehaviour & Collider must NOT fire Awake/OnEnable
            const string prefabPath = "Assets/PreviewActor.prefab";
            string prefabGuid = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(m_Project, prefabPath), "%YAML 1.1\n");
            File.WriteAllText(Path.Combine(m_Project, prefabPath + ".meta"), $"fileFormatVersion: 2\nguid: {prefabGuid}\nPrefabImporter:\n");
            GameObject prefabGo;
            using (ObjectRegistry.AsAssets())
            {
                prefabGo = new GameObject("PreviewActor") { IsPersistentAsset = true };
                prefabGo.AddComponent<PreviewSideEffectProbe>();
                prefabGo.AddComponent<BoxCollider>();
                m_CreatedObjects.Add(prefabGo);
            }
            PreviewSideEffectProbe.AwakeCount = 0;
            PreviewSideEffectProbe.OnEnableCount = 0;
            PreviewSideEffectProbe.OnDestroyCount = 0;
            // Positive control: normal instantiation of this [ExecuteAlways] prefab DOES invoke Awake & OnEnable.
            var controlInst = Object.Instantiate(prefabGo);
            Assert.Equal(1, PreviewSideEffectProbe.AwakeCount);
            Assert.Equal(1, PreviewSideEffectProbe.OnEnableCount);
            Object.DestroyImmediate(controlInst);
            Assert.Equal(1, PreviewSideEffectProbe.OnDestroyCount);
            var prefabLoaded = new LoadedFile { Path = prefabPath, Guid = prefabGuid, MainObject = prefabGo };
            prefabLoaded.Objects[100000] = prefabGo;
            AssetDatabaseRuntime.AddLoaded(prefabLoaded);
            m_LoadedFiles.Add(prefabLoaded);
            AssetDatabase.Refresh();

            byte[] BuildPreviewReq(string path, int prim = 0) => BuildReq(w =>
            {
                WriteUtf8(w, path);
                w.Write(256);      // width
                w.Write(256);      // height
                w.Write(25f);      // yaw
                w.Write(15f);      // pitch
                w.Write(1f);       // zoom
                w.Write(prim);     // primitiveShape (int32)
                w.Write((byte)1);  // lightEnabled
                w.Write((byte)0);  // wireframe
            });

            var texResp = DecodeUbr1Object(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAssetPreviewUpdate, BuildPreviewReq(texPath)));
            Assert.Equal("texture", texResp["kind"]);
            Assert.Equal(16L, texResp["width"]);
            Assert.Equal(8L, texResp["height"]);
            Assert.Equal("RGBA32", texResp["formatName"]);

            var matResp = DecodeUbr1Object(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAssetPreviewUpdate, BuildPreviewReq(matPath, prim: 1)));
            Assert.Equal("material", matResp["kind"]);
            Assert.Equal(256L, matResp["width"]);
            Assert.Equal(256L, matResp["height"]);
            Assert.Equal("Tests/E012PreviewMat", matResp["formatName"]);
            Assert.True((long)matResp["vertexCount"]! > 0);

            int awakeBefore = PreviewSideEffectProbe.AwakeCount;
            int enableBefore = PreviewSideEffectProbe.OnEnableCount;
            int destroyBefore = PreviewSideEffectProbe.OnDestroyCount;
            var prefabResp = DecodeUbr1Object(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpAssetPreviewUpdate, BuildPreviewReq(prefabPath)));
            Assert.Equal("prefab", prefabResp["kind"]);
            Assert.Equal(awakeBefore, PreviewSideEffectProbe.AwakeCount);
            Assert.Equal(enableBefore, PreviewSideEffectProbe.OnEnableCount);
            Assert.Equal(destroyBefore, PreviewSideEffectProbe.OnDestroyCount);

            // Also verify Play Mode preview on a fresh prefab with a normal MonoBehaviour never fires Awake/OnEnable.
            const string playPrefabPath = "Assets/PreviewActorPlay.prefab";
            string playPrefabGuid = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(m_Project, playPrefabPath), "%YAML 1.1\n");
            File.WriteAllText(Path.Combine(m_Project, playPrefabPath + ".meta"), $"fileFormatVersion: 2\nguid: {playPrefabGuid}\nPrefabImporter:\n");
            GameObject playPrefabGo;
            using (ObjectRegistry.AsAssets())
            {
                playPrefabGo = new GameObject("PreviewActorPlay") { IsPersistentAsset = true };
                playPrefabGo.AddComponent<PlayModeSideEffectProbe>();
                m_CreatedObjects.Add(playPrefabGo);
            }
            PlayModeSideEffectProbe.AwakeCount = 0;
            PlayModeSideEffectProbe.OnEnableCount = 0;
            var playPrefabLoaded = new LoadedFile { Path = playPrefabPath, Guid = playPrefabGuid, MainObject = playPrefabGo };
            playPrefabLoaded.Objects[100001] = playPrefabGo;
            AssetDatabaseRuntime.AddLoaded(playPrefabLoaded);
            m_LoadedFiles.Add(playPrefabLoaded);
            AssetDatabase.Refresh();

            EditorSession.IsPlaying = true;
            try
            {
                // Positive control: normal instantiation in Play Mode fires Awake & OnEnable.
                var playControl = Object.Instantiate(playPrefabGo);
                Assert.Equal(1, PlayModeSideEffectProbe.AwakeCount);
                Assert.Equal(1, PlayModeSideEffectProbe.OnEnableCount);
                Object.DestroyImmediate(playControl);

                var playPrefabResp = DecodeUbr1Object(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                    OpAssetPreviewUpdate, BuildPreviewReq(playPrefabPath)));
                Assert.Equal("prefab", playPrefabResp["kind"]);
                Assert.Equal(1, PlayModeSideEffectProbe.AwakeCount);
                Assert.Equal(1, PlayModeSideEffectProbe.OnEnableCount);
            }
            finally
            {
                EditorSession.IsPlaying = false;
            }
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                if (sc.IsValid() && sc.isLoaded)
                {
                    Assert.DoesNotContain(
                        sc.GetRootGameObjects(),
                        go => go.name.StartsWith("__UnboundPreview", StringComparison.Ordinal));
                }
            }
        }
    }
}
