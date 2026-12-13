#pragma warning disable CS0618
using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>ModelImporter settings/aliases/sourceAvatar/ExtractTextures and AudioImporter
    /// per-platform sample setting overrides, measured against Unity 6000.0.71f1
    /// (tests/projects/modelaudioimporters).</summary>
    [Collection("EditorState")]
    public sealed class ModelAudioImportersTests : IDisposable
    {
        const string FbxGuid = "11111111111111111111111111111111";
        const string FbxPath = "Assets/Models/Test.fbx";
        const string ObjGuid = "22222222222222222222222222222222";
        const string ObjPath = "Assets/Models/Test.obj";
        const string RigGuid = "33333333333333333333333333333333";
        const string RigPath = "Assets/Models/Rig.fbx";
        const string WavGuid = "44444444444444444444444444444444";
        const string WavPath = "Assets/Audio/Test.wav";

        static string SampleModelMeta(string guid) =>
            "fileFormatVersion: 2\n" +
            "guid: " + guid + "\n" +
            "ModelImporter:\n" +
            "  serializedVersion: 22200\n" +
            "  internalIDToNameTable: []\n" +
            "  externalObjects: {}\n" +
            "  materials:\n" +
            "    materialImportMode: 2\n" +
            "    materialName: 0\n" +
            "    materialSearch: 1\n" +
            "    materialLocation: 1\n" +
            "  animations:\n" +
            "    legacyGenerateAnimations: 4\n" +
            "    bakeSimulation: 0\n" +
            "    resampleCurves: 1\n" +
            "    optimizeGameObjects: 0\n" +
            "    removeConstantScaleCurves: 0\n" +
            "    motionNodeName: \n" +
            "    importAnimatedCustomProperties: 0\n" +
            "    importConstraints: 0\n" +
            "    animationCompression: 1\n" +
            "    animationRotationError: 0.5\n" +
            "    animationPositionError: 0.5\n" +
            "    animationScaleError: 0.5\n" +
            "    animationWrapMode: 0\n" +
            "    extraExposedTransformPaths: []\n" +
            "    extraUserProperties: []\n" +
            "    clipAnimations: []\n" +
            "    isReadable: 0\n" +
            "  meshes:\n" +
            "    globalScale: 1\n" +
            "    meshCompression: 0\n" +
            "    addColliders: 0\n" +
            "    useSRGBMaterialColor: 1\n" +
            "    sortHierarchyByName: 1\n" +
            "    importVisibility: 1\n" +
            "    importBlendShapes: 1\n" +
            "    importCameras: 1\n" +
            "    importLights: 1\n" +
            "    swapUVChannels: 0\n" +
            "    generateSecondaryUV: 0\n" +
            "    useFileUnits: 1\n" +
            "    keepQuads: 0\n" +
            "    weldVertices: 1\n" +
            "    bakeAxisConversion: 0\n" +
            "    preserveHierarchy: 0\n" +
            "    skinWeightsMode: 0\n" +
            "    maxBonesPerVertex: 4\n" +
            "    minBoneWeight: 0.001\n" +
            "    optimizeBones: 1\n" +
            "    meshOptimizationFlags: -1\n" +
            "    indexFormat: 0\n" +
            "    secondaryUVAngleDistortion: 8\n" +
            "    secondaryUVAreaDistortion: 15.000001\n" +
            "    secondaryUVHardAngle: 88\n" +
            "    secondaryUVMarginMethod: 1\n" +
            "    secondaryUVMinLightmapResolution: 40\n" +
            "    secondaryUVMinObjectScale: 1\n" +
            "    secondaryUVPackMargin: 4\n" +
            "    useFileScale: 1\n" +
            "    strictVertexDataChecks: 0\n" +
            "  tangentSpace:\n" +
            "    normalSmoothAngle: 60\n" +
            "    normalImportMode: 0\n" +
            "    tangentImportMode: 3\n" +
            "    normalCalculationMode: 4\n" +
            "    legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes: 0\n" +
            "    blendShapeNormalImportMode: 1\n" +
            "    normalSmoothingSource: 0\n" +
            "  referencedClips: []\n" +
            "  importAnimation: 1\n" +
            "  lastHumanDescriptionAvatarSource: {instanceID: 0}\n" +
            "  autoGenerateAvatarMappingIfUnspecified: 1\n" +
            "  animationType: 2\n" +
            "  humanoidOversampling: 1\n" +
            "  avatarSetup: 0\n" +
            "  importBlendShapeDeformPercent: 1\n" +
            "  userData: \n" +
            "  assetBundleName: \n" +
            "  assetBundleVariant: \n";

        static string SampleAudioMeta(string guid, string overridesBlock = "  platformSettingOverrides: {}\n") =>
            "fileFormatVersion: 2\n" +
            "guid: " + guid + "\n" +
            "AudioImporter:\n" +
            "  externalObjects: {}\n" +
            "  serializedVersion: 8\n" +
            "  defaultSettings:\n" +
            "    serializedVersion: 2\n" +
            "    loadType: 0\n" +
            "    sampleRateSetting: 0\n" +
            "    sampleRateOverride: 44100\n" +
            "    compressionFormat: 1\n" +
            "    quality: 1\n" +
            "    conversionMode: 0\n" +
            "    preloadAudioData: 0\n" +
            overridesBlock +
            "  forceToMono: 0\n" +
            "  normalize: 1\n" +
            "  loadInBackground: 0\n" +
            "  ambisonic: 0\n" +
            "  3D: 1\n" +
            "  userData: \n" +
            "  assetBundleName: \n" +
            "  assetBundleVariant: \n";

        readonly List<Object> m_Objects = new List<Object>();
        readonly List<string> m_AdoptedGuids = new List<string>();
        readonly IDisposable m_Listing;
        readonly string m_PrevProject;
        readonly string m_TempRoot;

        public ModelAudioImportersTests()
        {
            m_TempRoot = Path.Combine(Path.GetTempPath(), "unbound-modelaudio-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(m_TempRoot, "Assets", "Models"));
            Directory.CreateDirectory(Path.Combine(m_TempRoot, "Assets", "Audio"));
            m_PrevProject = ProjectInfo.ProjectPath;
            ProjectInfo.ProjectPath = m_TempRoot;
            AssetDatabase.SetRootsForTests(("Assets", true));
            m_Listing = AssetDatabase.ListForTests($$"""
                [
                  {"guid":"00000000000000001000000000000000","path":"Assets","kind":"folder","importer":"DefaultImporter","labels":[]},
                  {"guid":"{{FbxGuid}}","path":"{{FbxPath}}","kind":"model","importer":"ModelImporter","labels":[]},
                  {"guid":"{{ObjGuid}}","path":"{{ObjPath}}","kind":"model","importer":"ModelImporter","labels":[]},
                  {"guid":"{{RigGuid}}","path":"{{RigPath}}","kind":"model","importer":"ModelImporter","labels":[]},
                  {"guid":"{{WavGuid}}","path":"{{WavPath}}","kind":"audio","importer":"AudioImporter","labels":[]}
                ]
                """);
        }

        public void Dispose()
        {
            foreach (var guid in m_AdoptedGuids) AssetDatabaseRuntime.Invalidate(guid);
            AssetImporter.Evict(FbxPath);
            AssetImporter.Evict(ObjPath);
            AssetImporter.Evict(RigPath);
            AssetImporter.Evict(WavPath);
            foreach (var obj in m_Objects)
                if (obj != null) Object.DestroyImmediate(obj, true);
            m_Listing.Dispose();
            AssetDatabase.SetRootsForTests(null);
            ProjectInfo.ProjectPath = m_PrevProject;
            try { Directory.Delete(m_TempRoot, true); } catch { }
        }

        ModelImporter CreateModelImporter(string path = FbxPath, string guid = FbxGuid, string metaText = null)
        {
            metaText ??= SampleModelMeta(guid);
            var body = UnityYamlText.ParseTopLevel(metaText).Get("ModelImporter").ToNode();
            var imp = (ModelImporter)AssetImporter.FromMeta(path, guid, "ModelImporter", body);
            m_Objects.Add(imp);
            return imp;
        }

        AudioImporter CreateAudioImporter(string metaText = null)
        {
            metaText ??= SampleAudioMeta(WavGuid);
            var body = UnityYamlText.ParseTopLevel(metaText).Get("AudioImporter").ToNode();
            var imp = (AudioImporter)AssetImporter.FromMeta(WavPath, WavGuid, "AudioImporter", body);
            m_Objects.Add(imp);
            return imp;
        }

        [Fact]
        public void ModelImporter_MeshOptimizationFlags_Aliases_And_RangeValidation()
        {
            using var _ = TestRelease.Pin("6000.0.71f1");
            var m = CreateModelImporter();

            Assert.Equal(MeshOptimizationFlags.Everything, m.meshOptimizationFlags);
            Assert.True(m.optimizeMeshPolygons);
            Assert.True(m.optimizeMeshVertices);
            Assert.True(m.optimizeMesh);

            m.optimizeMeshPolygons = false;
            Assert.Equal((MeshOptimizationFlags)(-2), m.meshOptimizationFlags);
            Assert.False(m.optimizeMeshPolygons);
            Assert.True(m.optimizeMeshVertices);
            Assert.True(m.optimizeMesh);

            m.meshOptimizationFlags = 0;
            Assert.False(m.optimizeMesh);
            m.optimizeMesh = false;
            Assert.Equal(MeshOptimizationFlags.PolygonOrder, m.meshOptimizationFlags);
            Assert.True(m.optimizeMeshPolygons);
            Assert.False(m.optimizeMeshVertices);
            m.meshOptimizationFlags = MeshOptimizationFlags.VertexOrder;
            m.optimizeMesh = false;
            Assert.Equal(MeshOptimizationFlags.PolygonOrder, m.meshOptimizationFlags);
            m.optimizeMesh = true;
            Assert.Equal(MeshOptimizationFlags.Everything, m.meshOptimizationFlags);
            m.optimizeMesh = false;
            Assert.Equal((MeshOptimizationFlags)(-3), m.meshOptimizationFlags);
            Assert.True(m.optimizeMeshPolygons);
            Assert.False(m.optimizeMeshVertices);
            Assert.True(m.optimizeMesh);

            // Obsolete aliases & splitTangentsAcrossSeams
            m.normalImportMode = ModelImporterTangentSpaceMode.None;
            Assert.Equal(ModelImporterNormals.None, m.importNormals);
            m.importTangents = ModelImporterTangents.CalculateLegacy;
            Assert.False(m.splitTangentsAcrossSeams);
            m.splitTangentsAcrossSeams = true;
            Assert.Equal(ModelImporterTangents.CalculateLegacyWithSplitTangents, m.importTangents);
            Assert.True(m.splitTangentsAcrossSeams);
            m.splitTangentsAcrossSeams = false;
            Assert.Equal(ModelImporterTangents.CalculateLegacy, m.importTangents);
            m.importTangents = ModelImporterTangents.CalculateMikk;
            m.splitTangentsAcrossSeams = true;
            Assert.Equal(ModelImporterTangents.CalculateMikk, m.importTangents);
            m.resampleRotations = false;
            Assert.False(m.resampleCurves);

            // Range validation and Standard skinWeights warning (Unity 6000.0)
            var exBones = Assert.Throws<ArgumentOutOfRangeException>(() => m.maxBonesPerVertex = 0);
            Assert.Equal("maxBonesPerVertex", exBones.ParamName);
            Assert.Throws<ArgumentOutOfRangeException>(() => m.maxBonesPerVertex = 256);
            var exWeight = Assert.Throws<ArgumentOutOfRangeException>(() => m.minBoneWeight = -0.1f);
            Assert.Equal("minBoneWeight", exWeight.ParamName);
            Assert.Throws<ArgumentOutOfRangeException>(() => m.minBoneWeight = 1.1f);
            Assert.Throws<ArgumentOutOfRangeException>(() => m.minBoneWeight = float.NaN);
            {
                var prev = Debug.unityLogger.logHandler;
                var cap = new TestLogCapture();
                Debug.unityLogger.logHandler = cap;
                try
                {
                    m.skinWeights = ModelImporterSkinWeights.Standard;
                    m.maxBonesPerVertex = 1;
                    m.minBoneWeight = 0f;
                    Assert.Equal(1, m.maxBonesPerVertex);
                    Assert.Equal(0f, m.minBoneWeight);
                    Assert.Contains("ModelImporter.maxBonesPerVertex is ignored unless ModelImporter.skinWeights is set to ModelImporterSkinWeights.Custom.", cap.Messages);
                    Assert.Contains("ModelImporter.minBoneWeight is ignored unless ModelImporter.skinWeights is set to ModelImporterSkinWeights.Custom.", cap.Messages);

                    cap.Messages.Clear();
                    m.skinWeights = ModelImporterSkinWeights.Custom;
                    m.maxBonesPerVertex = 255;
                    m.minBoneWeight = 1f;
                    Assert.Equal(255, m.maxBonesPerVertex);
                    Assert.Equal(1f, m.minBoneWeight);
                    Assert.Empty(cap.Messages);
                }
                finally
                {
                    Debug.unityLogger.logHandler = prev;
                }
            }

            // Null normalization
            m.extraExposedTransformPaths = null;
            Assert.Empty(m.extraExposedTransformPaths);
            m.extraUserProperties = null;
            Assert.Empty(m.extraUserProperties);
            m.motionNodeName = null;
            Assert.Equal("", m.motionNodeName);

            // Extension capabilities (Unity 6000.0 docs: UseFileUnits is supported only on .max files)
            Assert.False(m.isUseFileUnitsSupported);
            Assert.False(CreateModelImporter(ObjPath, ObjGuid).isUseFileUnitsSupported);
            Assert.False(CreateModelImporter("Assets/Models/Test.mb", "55555555555555555555555555555555").isUseFileUnitsSupported);
            Assert.False(CreateModelImporter("Assets/Models/Test.3ds", "66666666666666666666666666666666").isUseFileUnitsSupported);
            Assert.True(CreateModelImporter("Assets/Models/Test.max", "77777777777777777777777777777777").isUseFileUnitsSupported);
            Assert.True(CreateModelImporter("Assets/Models/Test.MAX", "88888888888888888888888888888888").isUseFileUnitsSupported);

            // Legacy pre-19300 .meta fallbacks match crates/unbound-assets/src/model.rs
            const string legacyMeta =
                "fileFormatVersion: 2\n" +
                "guid: 11111111111111111111111111111111\n" +
                "ModelImporter:\n" +
                "  serializedVersion: 23\n" +
                "  materials:\n" +
                "    materialImportMode: 2\n" +
                "  meshes:\n" +
                "    optimizeMeshForGPU: 0\n" +
                "  animationType: 3\n";
            var legacy = CreateModelImporter(FbxPath, FbxGuid, legacyMeta);
            Assert.Equal(ModelImporterMaterialLocation.External, legacy.materialLocation);
            Assert.Equal(ModelImporterSecondaryUVMarginMethod.Manual, legacy.secondaryUVMarginMethod);
            Assert.Equal(MeshOptimizationFlags.PolygonOrder, legacy.meshOptimizationFlags);
            Assert.Equal(ModelImporterAvatarSetup.CreateFromThisModel, legacy.avatarSetup);

            // Legacy copyAvatar upgrade and animationType consistency match crates/unbound-assets/src/model.rs
            var rigAvatar = (Avatar)ObjectConstruction.CreateWithBacking(typeof(Avatar));
            rigAvatar.name = "LegacyRigAvatar";
            m_Objects.Add(rigAvatar);
            AssetDatabaseRuntime.Adopt(RigGuid, RigPath, rigAvatar, 9000000);
            m_AdoptedGuids.Add(RigGuid);

            string legacyCopy1Meta =
                "fileFormatVersion: 2\n" +
                $"guid: {FbxGuid}\n" +
                "ModelImporter:\n" +
                "  serializedVersion: 23\n" +
                "  animationType: 3\n" +
                "  copyAvatar: 1\n" +
                $"  lastHumanDescriptionAvatarSource: {{fileID: 9000000, guid: {RigGuid}, type: 3}}\n";
            var legacyCopy1 = CreateModelImporter(FbxPath, FbxGuid, legacyCopy1Meta);
            Assert.Equal(ModelImporterAvatarSetup.CopyFromOther, legacyCopy1.avatarSetup);
            Assert.Same(rigAvatar, legacyCopy1.sourceAvatar);
            legacyCopy1.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
            Assert.Equal(ModelImporterAvatarSetup.CreateFromThisModel, legacyCopy1.avatarSetup);
            Assert.Same(rigAvatar, legacyCopy1.sourceAvatar);

            string legacyCopy0Meta =
                "fileFormatVersion: 2\n" +
                $"guid: {FbxGuid}\n" +
                "ModelImporter:\n" +
                "  serializedVersion: 23\n" +
                "  animationType: 3\n" +
                "  copyAvatar: 0\n" +
                $"  lastHumanDescriptionAvatarSource: {{fileID: 9000000, guid: {RigGuid}, type: 3}}\n";
            var legacyCopy0 = CreateModelImporter(FbxPath, FbxGuid, legacyCopy0Meta);
            Assert.Equal(ModelImporterAvatarSetup.CreateFromThisModel, legacyCopy0.avatarSetup);
            Assert.Null(legacyCopy0.sourceAvatar);

            string legacyNoneMeta =
                "fileFormatVersion: 2\n" +
                $"guid: {FbxGuid}\n" +
                "ModelImporter:\n" +
                "  serializedVersion: 23\n" +
                "  animationType: 0\n" +
                "  copyAvatar: 0\n";
            var legacyNone = CreateModelImporter(FbxPath, FbxGuid, legacyNoneMeta);
            Assert.Equal(ModelImporterAvatarSetup.NoAvatar, legacyNone.avatarSetup);

            string v27GenericCopy1Meta =
                "fileFormatVersion: 2\n" +
                $"guid: {FbxGuid}\n" +
                "ModelImporter:\n" +
                "  serializedVersion: 27\n" +
                "  animationType: 2\n" +
                "  copyAvatar: 1\n" +
                $"  lastHumanDescriptionAvatarSource: {{fileID: 9000000, guid: {RigGuid}, type: 3}}\n";
            var v27Generic = CreateModelImporter(FbxPath, FbxGuid, v27GenericCopy1Meta);
            Assert.Equal(ModelImporterAvatarSetup.NoAvatar, v27Generic.avatarSetup);
            Assert.Null(v27Generic.sourceAvatar);
        }

        [Fact]
        public void ModelImporter_SourceAvatar_Transitions_MetaRewrite_And_ExtractTextures()
        {
            using var _ = TestRelease.Pin("6000.0.71f1");
            var rigAvatar = (Avatar)ObjectConstruction.CreateWithBacking(typeof(Avatar));
            rigAvatar.name = "RigAvatar";
            m_Objects.Add(rigAvatar);
            AssetDatabaseRuntime.Adopt(RigGuid, RigPath, rigAvatar, 9000000);
            m_AdoptedGuids.Add(RigGuid);

            string metaText = SampleModelMeta(FbxGuid);
            var m = CreateModelImporter(FbxPath, FbxGuid, metaText);

            // Transitions measured in Unity 6000.0.71f1
            Assert.Equal(ModelImporterAvatarSetup.NoAvatar, m.avatarSetup);
            m.sourceAvatar = rigAvatar;
            Assert.Equal(ModelImporterAvatarSetup.CopyFromOther, m.avatarSetup);
            Assert.Same(rigAvatar, m.sourceAvatar);

            m.sourceAvatar = null;
            Assert.Equal(ModelImporterAvatarSetup.CreateFromThisModel, m.avatarSetup);
            Assert.Null(m.sourceAvatar);

            m.animationType = ModelImporterAnimationType.None;
            Assert.Equal(ModelImporterAvatarSetup.NoAvatar, m.avatarSetup);
            m.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
            Assert.Equal(ModelImporterAvatarSetup.NoAvatar, m.avatarSetup);
            m.animationType = ModelImporterAnimationType.Human;
            Assert.Equal(ModelImporterAvatarSetup.CreateFromThisModel, m.avatarSetup);

            m.animationType = ModelImporterAnimationType.Generic;
            m.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
            m.animationType = ModelImporterAnimationType.Legacy;
            Assert.Equal(ModelImporterAvatarSetup.NoAvatar, m.avatarSetup);

            // Persist sourceAvatar and dynamic arrays to .meta
            m.animationType = ModelImporterAnimationType.Generic;
            m.sourceAvatar = rigAvatar;
            m.extraExposedTransformPaths = new[] { "Root/BoneA", "Root/BoneB" };
            m.extraUserProperties = new[] { "PropOne" };
            m.autoGenerateAvatarMappingIfUnspecified = false;
            var unwritten = new List<string>();
            string rewritten = ImporterMeta.Rewritten(metaText, "ModelImporter", m.m_Settings, m.SavedSettings(), ("", "", ""), "", unwritten);
            Assert.NotNull(rewritten);
            Assert.Empty(unwritten);
            Assert.Contains("  lastHumanDescriptionAvatarSource: {fileID: 9000000, guid: " + RigGuid + ", type: 3}\n", rewritten);
            Assert.Contains("    extraExposedTransformPaths:\n    - Root/BoneA\n    - Root/BoneB\n", rewritten);
            Assert.Contains("    extraUserProperties:\n    - PropOne\n", rewritten);
            Assert.Contains("  autoGenerateAvatarMappingIfUnspecified: 0\n", rewritten);

            // Reimported resets autoGenerateAvatarMappingIfUnspecified to true in memory without
            // making an unedited importer dirty on disk (WriteImportSettingsIfDirty sees no diff)
            // and refreshes m_ImportedSettings so no-op AssetPostprocessors don't re-trigger writes.
            m.SettingsWritten();
            m.Reimported();
            Assert.True(m.autoGenerateAvatarMappingIfUnspecified);
            Assert.Equal(MetaSettings.ToJson(m.m_Settings), m.m_ImportedSettings);
            Assert.Null(ImporterMeta.Rewritten(rewritten, "ModelImporter", m.m_Settings, m.SavedSettings(), ("", "", ""), "", unwritten));
            // Subsequent unrelated edit writes the reset value (1) along with the new edit.
            m.keepQuads = true;
            string afterNextEdit = ImporterMeta.Rewritten(rewritten, "ModelImporter", m.m_Settings, m.SavedSettings(), ("", "", ""), "", unwritten);
            Assert.NotNull(afterNextEdit);
            Assert.Contains("  autoGenerateAvatarMappingIfUnspecified: 1\n", afterNextEdit);
            Assert.Contains("    keepQuads: 1\n", afterNextEdit);

            // Reload from written meta resolves sourceAvatar back
            var mReload = CreateModelImporter(FbxPath, FbxGuid, rewritten);
            Assert.Same(rigAvatar, mReload.sourceAvatar);

            // Assigning a humanoid Avatar with populated HumanDescription logs Stubs.Ignored loudly
            var humRoot = new GameObject("HumRoot");
            m_Objects.Add(humRoot);
            var humanAvatar = AvatarBuilder.BuildHumanAvatar(humRoot, new HumanDescription
            {
                human = new[] { new HumanBone { humanName = "Hips", boneName = "Hips" } },
                skeleton = new[] { new SkeletonBone { name = "Hips", scale = Vector3.one } },
            });
            m_Objects.Add(humanAvatar);
            {
                var prev = Debug.unityLogger.logHandler;
                var cap = new TestLogCapture();
                Debug.unityLogger.logHandler = cap;
                Stubs.Forget("UnityEditor.ModelImporter.sourceAvatar.HumanDescription");
                try
                {
                    m.sourceAvatar = humanAvatar;
                    Assert.Contains(cap.Messages, msg => msg.Contains("sourceAvatar", StringComparison.Ordinal));
                }
                finally
                {
                    Stubs.Forget("UnityEditor.ModelImporter.sourceAvatar.HumanDescription");
                    Debug.unityLogger.logHandler = prev;
                }
            }

            // ExtractTextures: empty/null throw with ParamName matching folderPath, external-texture FBX
            // with "Content" in filename returns true (no false positive), embedded FBX logs Ignored
            var exEmpty = Assert.Throws<ArgumentException>(() => m.ExtractTextures(""));
            Assert.Equal("The path cannot be empty", exEmpty.Message);
            Assert.Equal("", exEmpty.ParamName);
            var exNull = Assert.Throws<ArgumentException>(() => m.ExtractTextures(null));
            Assert.Equal("The path cannot be empty", exNull.Message);
            Assert.Null(exNull.ParamName);
            Assert.True(m.ExtractTextures("Assets/Extracted"));

            File.WriteAllText(Path.Combine(m_TempRoot, FbxPath),
                "; ASCII FBX with external texture path containing 'Content' and empty Content placeholder\n" +
                "Objects: {\n" +
                "  Video: 1, \"Video::Tex\", \"Clip\" {\n" +
                "    FileName: \"Assets/Content/Textures/albedo.png\"\n" +
                "    Content: \n" +
                "  }\n" +
                "}\n");
            Assert.True(m.ExtractTextures("Assets/Extracted"));

            File.WriteAllText(Path.Combine(m_TempRoot, FbxPath),
                "; ASCII FBX with multi-line embedded texture Content inside Video node\n" +
                "Objects: {\n" +
                "  Video: 1, \"Video::Tex\", \"Clip\" {\n" +
                "    Type: \"Clip\"\n" +
                "    Content: ,\n" +
                "    \"AAAA\"\n" +
                "  }\n" +
                "}\n");
            {
                var prev = Debug.unityLogger.logHandler;
                var cap = new TestLogCapture();
                Debug.unityLogger.logHandler = cap;
                Stubs.Forget("UnityEditor.ModelImporter.ExtractTextures.Embedded");
                try
                {
                    Assert.False(m.ExtractTextures("Assets/Extracted"));
                    Assert.Contains(cap.Messages, msg => msg.Contains("ModelImporter.ExtractTextures", StringComparison.Ordinal));
                }
                finally
                {
                    Stubs.Forget("UnityEditor.ModelImporter.ExtractTextures.Embedded");
                    Debug.unityLogger.logHandler = prev;
                }
            }

            File.WriteAllText(Path.Combine(m_TempRoot, FbxPath),
                "; ASCII FBX with single-line embedded texture Content inside Video node\n" +
                "Objects: {\n" +
                "  Video: 1, \"Video::Tex\", \"Clip\" {\n" +
                "    Type: \"Clip\"\n" +
                "    Content: ,\"AAAA\"\n" +
                "  }\n" +
                "}\n");
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new TestLogCapture();
            Debug.unityLogger.logHandler = capture;
            Stubs.Forget("UnityEditor.ModelImporter.ExtractTextures.Embedded");
            try
            {
                Assert.False(m.ExtractTextures("Assets/Extracted"));
                Assert.Contains(capture.Messages, msg => msg.Contains("ModelImporter.ExtractTextures", StringComparison.Ordinal));
            }
            finally
            {
                Stubs.Forget("UnityEditor.ModelImporter.ExtractTextures.Embedded");
                Debug.unityLogger.logHandler = prevHandler;
            }

            // Binary FBX (v7400 32-bit and v7500 64-bit): external Filename with "Content" -> true,
            // empty Video/Content -> true, non-empty Video/Content -> false + Stubs.Ignored,
            // malformed negative signed propListLen -> returns true without crashing.
            File.WriteAllBytes(Path.Combine(m_TempRoot, FbxPath),
                BuildBinaryFbx(7400, "Filename", BuildFbxStringProp("Assets/Content/tex.png")));
            Assert.True(m.ExtractTextures("Assets/Extracted"));

            File.WriteAllBytes(Path.Combine(m_TempRoot, FbxPath),
                BuildBinaryFbx(7400, "Content", BuildFbxRawProp(Array.Empty<byte>())));
            Assert.True(m.ExtractTextures("Assets/Extracted"));

            foreach (uint ver in new[] { 7400u, 7500u })
            {
                File.WriteAllBytes(Path.Combine(m_TempRoot, FbxPath),
                    BuildBinaryFbx(ver, "Content", BuildFbxRawProp(new byte[] { 1, 2, 3, 4 })));
                var prev = Debug.unityLogger.logHandler;
                var cap = new TestLogCapture();
                Debug.unityLogger.logHandler = cap;
                Stubs.Forget("UnityEditor.ModelImporter.ExtractTextures.Embedded");
                try
                {
                    Assert.False(m.ExtractTextures("Assets/Extracted"));
                    Assert.Contains(cap.Messages, msg => msg.Contains("ModelImporter.ExtractTextures", StringComparison.Ordinal));
                }
                finally
                {
                    Stubs.Forget("UnityEditor.ModelImporter.ExtractTextures.Embedded");
                    Debug.unityLogger.logHandler = prev;
                }
            }

            File.WriteAllBytes(Path.Combine(m_TempRoot, FbxPath), BuildMalformedV7500Fbx(endOffset: 100L, propListLen: -32L));
            Assert.True(m.ExtractTextures("Assets/Extracted"));

            // Malformed v7500 Objects -> Video -> Content with pos < endOffset < nameStart:
            // Content starts at 27 + (25 + 7) + (25 + 5) = 89; setting endOffset = 92 (< 114)
            // fails underflow check if endOffset < nameStart is omitted.
            var malformedContent = BuildBinaryFbx(7500, "Content", BuildFbxRawProp(new byte[] { 1, 2, 3, 4 }));
            BitConverter.GetBytes(92L).CopyTo(malformedContent, 89);
            File.WriteAllBytes(Path.Combine(m_TempRoot, FbxPath), malformedContent);
            Assert.True(m.ExtractTextures("Assets/Extracted"));
        }

        static byte[] BuildFbxStringProp(string s)
        {
            var utf8 = System.Text.Encoding.UTF8.GetBytes(s);
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write((byte)'S');
            bw.Write((uint)utf8.Length);
            bw.Write(utf8);
            return ms.ToArray();
        }

        static byte[] BuildFbxRawProp(byte[] payload)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write((byte)'R');
            bw.Write((uint)payload.Length);
            bw.Write(payload);
            return ms.ToArray();
        }

        static byte[] BuildBinaryFbx(uint version, string childName, byte[] childProp)
        {
            bool wide = version >= 7500;
            int hdr = wide ? 25 : 13;
            int sentinel = hdr;
            byte[] WriteNode(long startOffset, string name, long numProps, byte[] props, byte[] children)
            {
                var nameBytes = System.Text.Encoding.ASCII.GetBytes(name);
                long endOffset = startOffset + hdr + nameBytes.Length + props.Length + children.Length + (children.Length > 0 ? sentinel : 0);
                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms);
                if (wide)
                {
                    bw.Write(endOffset);
                    bw.Write(numProps);
                    bw.Write((long)props.Length);
                }
                else
                {
                    bw.Write((uint)endOffset);
                    bw.Write((uint)numProps);
                    bw.Write((uint)props.Length);
                }
                bw.Write((byte)nameBytes.Length);
                bw.Write(nameBytes);
                bw.Write(props);
                bw.Write(children);
                if (children.Length > 0) bw.Write(new byte[sentinel]);
                return ms.ToArray();
            }

            long objectsStart = 27;
            long videoStart = objectsStart + hdr + "Objects".Length;
            long childStart = videoStart + hdr + "Video".Length;
            var childBytes = WriteNode(childStart, childName, 1, childProp, Array.Empty<byte>());
            var videoBytes = WriteNode(videoStart, "Video", 0, Array.Empty<byte>(), childBytes);
            var objectsBytes = WriteNode(objectsStart, "Objects", 0, Array.Empty<byte>(), videoBytes);

            using var outMs = new MemoryStream();
            using var outBw = new BinaryWriter(outMs);
            outBw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
            outBw.Write((byte)0x1A);
            outBw.Write((byte)0x00);
            outBw.Write(version);
            outBw.Write(objectsBytes);
            outBw.Write(new byte[sentinel]);
            return outMs.ToArray();
        }

        static byte[] BuildMalformedV7500Fbx(long endOffset, long propListLen)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
            bw.Write((byte)0x1A);
            bw.Write((byte)0x00);
            bw.Write(7500u);
            bw.Write(endOffset);
            bw.Write(0L);
            bw.Write(propListLen);
            bw.Write((byte)7);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("Objects"));
            bw.Write(new byte[64]);
            return ms.ToArray();
        }

        [Fact]
        public void AudioImporter_PlatformOverrides_Validation_Aliases_And_MetaPersistence()
        {
            using var _ = TestRelease.Pin("6000.0.71f1");
            string metaText = SampleAudioMeta(WavGuid);
            var a = CreateAudioImporter(metaText);

            Assert.False(a.ContainsSampleSettingsOverride("Android"));
            Assert.False(a.ContainsSampleSettingsOverride(BuildTargetGroup.Android));
            Assert.False(a.ContainsSampleSettingsOverride("Default"));
            Assert.False(a.ContainsSampleSettingsOverride((string)null));

            // WebGL default translation preserves loadType/quality/preload and sets OverrideSampleRate/44100/AAC;
            // XboxOne XMA unconditionally sets OverrideSampleRate/48000 (measured in Unity 6000.0.71f1).
            var origDef = a.defaultSampleSettings;
            var webglDef = a.GetOverrideSampleSettings("WebGL");
            Assert.Equal(AudioClipLoadType.DecompressOnLoad, webglDef.loadType);
            Assert.Equal(AudioSampleRateSetting.OverrideSampleRate, webglDef.sampleRateSetting);
            Assert.Equal(44100u, webglDef.sampleRateOverride);
            Assert.Equal(AudioCompressionFormat.AAC, webglDef.compressionFormat);

            var streamDef = origDef;
            streamDef.loadType = AudioClipLoadType.Streaming;
            streamDef.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
            streamDef.sampleRateOverride = 22050;
            streamDef.compressionFormat = AudioCompressionFormat.PCM;
            streamDef.quality = 0.35f;
            streamDef.preloadAudioData = true;
            a.defaultSampleSettings = streamDef;
            var webglStream = a.GetOverrideSampleSettings(BuildTargetGroup.WebGL);
            Assert.Equal(AudioClipLoadType.Streaming, webglStream.loadType);
            Assert.Equal(AudioSampleRateSetting.OverrideSampleRate, webglStream.sampleRateSetting);
            Assert.Equal(44100u, webglStream.sampleRateOverride);
            Assert.Equal(AudioCompressionFormat.AAC, webglStream.compressionFormat);
            Assert.Equal(0.35f, webglStream.quality);
            Assert.True(webglStream.preloadAudioData);

            var xmaDef = origDef;
            xmaDef.sampleRateSetting = AudioSampleRateSetting.OverrideSampleRate;
            xmaDef.sampleRateOverride = 22050;
            xmaDef.compressionFormat = AudioCompressionFormat.XMA;
            a.defaultSampleSettings = xmaDef;
            var xboxXma = a.GetOverrideSampleSettings(BuildTargetGroup.XboxOne);
            Assert.Equal(AudioSampleRateSetting.OverrideSampleRate, xboxXma.sampleRateSetting);
            Assert.Equal(48000u, xboxXma.sampleRateOverride);
            Assert.Equal(AudioCompressionFormat.XMA, xboxXma.compressionFormat);
            {
                var prev = Debug.unityLogger.logHandler;
                var cap = new TestLogCapture();
                Debug.unityLogger.logHandler = cap;
                const string keyGet = "UnityEditor.AudioImporter.GetOverrideSampleSettings.UnmeasuredPlatform.GameCoreXboxSeries";
                Stubs.Forget(keyGet);
                try
                {
                    a.GetOverrideSampleSettings(BuildTargetGroup.GameCoreXboxSeries);
                    Assert.Contains(cap.Messages, msg => msg.Contains("GameCoreXboxSeries", StringComparison.Ordinal));
                }
                finally
                {
                    Stubs.Forget(keyGet);
                    Debug.unityLogger.logHandler = prev;
                }
            }
            a.defaultSampleSettings = origDef;

            // Set Android (case-insensitive check), iPhone (check iOS alias), Switch (Nintendo Switch), Standalone
            var androidS = new AudioImporterSampleSettings
            {
                loadType = AudioClipLoadType.Streaming,
                sampleRateSetting = AudioSampleRateSetting.OverrideSampleRate,
                sampleRateOverride = 22050,
                compressionFormat = AudioCompressionFormat.ADPCM,
                quality = 0.5f,
                conversionMode = 1,
                preloadAudioData = true,
            };
            Assert.True(a.SetOverrideSampleSettings("android", androidS));
            Assert.True(a.ContainsSampleSettingsOverride(BuildTargetGroup.Android));
            Assert.Equal(22050u, a.GetOverrideSampleSettings(BuildTargetGroup.Android).sampleRateOverride);
            // Android supports MP3 (measured in Unity 6000.0.71f1)
            var androidMp3 = androidS; androidMp3.compressionFormat = AudioCompressionFormat.MP3;
            Assert.True(a.SetOverrideSampleSettings("Android", androidMp3));
            Assert.True(a.SetOverrideSampleSettings("Android", androidS));

            var iosS = new AudioImporterSampleSettings
            {
                loadType = AudioClipLoadType.CompressedInMemory,
                sampleRateSetting = AudioSampleRateSetting.OptimizeSampleRate,
                sampleRateOverride = 48000,
                compressionFormat = AudioCompressionFormat.Vorbis,
                quality = 0.75f,
                conversionMode = 0,
                preloadAudioData = false,
            };
            Assert.True(a.SetOverrideSampleSettings("iOS", iosS));
            Assert.True(a.ContainsSampleSettingsOverride("iPhone"));
            Assert.True(a.ContainsSampleSettingsOverride(BuildTargetGroup.iOS));
            Assert.Equal(48000u, a.Internal_GetOverrideSampleSettings("iPhone").sampleRateOverride);

            // Switch maps to "Nintendo Switch" in .meta and accepts both aliases
            var switchS = iosS; switchS.compressionFormat = AudioCompressionFormat.PCM;
            Assert.True(a.SetOverrideSampleSettings(BuildTargetGroup.Switch, switchS));
            Assert.True(a.ContainsSampleSettingsOverride("Nintendo Switch"));
            Assert.True(a.ContainsSampleSettingsOverride("Switch"));

            // Validation rejects unsupported platform/codec combinations and logs exact error on unknown platform
            var badAndroid = androidS; badAndroid.compressionFormat = AudioCompressionFormat.AAC;
            Assert.False(a.SetOverrideSampleSettings("Android", badAndroid));
            Assert.False(a.SetOverrideSampleSettings("WebGL", androidS)); // ADPCM unsupported on WebGL
            var webglMp3 = androidS; webglMp3.compressionFormat = AudioCompressionFormat.MP3;
            Assert.False(a.SetOverrideSampleSettings("WebGL", webglMp3)); // WebGL requires OverrideSampleRate + 44100
            webglMp3.sampleRateOverride = 44100;
            Assert.True(a.SetOverrideSampleSettings("WebGL", webglMp3)); // MP3 supported on WebGL (all loadTypes, 44100)
            Assert.Equal(AudioCompressionFormat.MP3, a.GetOverrideSampleSettings("WebGL").compressionFormat);
            Assert.True(a.ClearSampleSettingOverride("WebGL"));

            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new TestLogCapture();
            Debug.unityLogger.logHandler = capture;
            try
            {
                Assert.False(a.SetOverrideSampleSettings("Default", androidS));
                Assert.False(a.SetOverrideSampleSettings("NotAPlatform", androidS));
                Assert.False(a.SetOverrideSampleSettings(BuildTargetGroup.Unknown, androidS));
                Assert.Contains(capture.Messages, m => m == "Unknown platform passed to AudioImporter.SetOverrideSampleSettings (Unknown)");
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
            }

            // Unmeasured platform groups + non-base format log Stubs.Ignored independently per platform
            {
                var prev = Debug.unityLogger.logHandler;
                var cap = new TestLogCapture();
                Debug.unityLogger.logHandler = cap;
                const string keyXboxSeries = "UnityEditor.AudioImporter.SetOverrideSampleSettings.UnmeasuredPlatform.GameCoreXboxSeries";
                const string keySwitch2 = "UnityEditor.AudioImporter.SetOverrideSampleSettings.UnmeasuredPlatform.Switch2";
                Stubs.Forget(keyXboxSeries);
                Stubs.Forget(keySwitch2);
                try
                {
                    var xma = androidS; xma.compressionFormat = AudioCompressionFormat.XMA;
                    Assert.False(a.SetOverrideSampleSettings(BuildTargetGroup.GameCoreXboxSeries, xma));
                    Assert.False(a.SetOverrideSampleSettings(BuildTargetGroup.Switch2, xma));
                    Assert.Contains(cap.Messages, m => m.Contains("GameCoreXboxSeries", StringComparison.Ordinal));
                    Assert.Contains(cap.Messages, m => m.Contains("Switch2", StringComparison.Ordinal));
                }
                finally
                {
                    Stubs.Forget(keyXboxSeries);
                    Stubs.Forget(keySwitch2);
                    Debug.unityLogger.logHandler = prev;
                }
            }

            // Rewrite .meta has sorted canonical keys (Android, Nintendo Switch, iPhone) with serializedVersion: 2
            var unwritten = new List<string>();
            string rewritten = ImporterMeta.Rewritten(metaText, "AudioImporter", a.m_Settings, a.SavedSettings(), ("", "", ""), "", unwritten);
            Assert.NotNull(rewritten);
            Assert.Empty(unwritten);
            int idxAndroid = rewritten.IndexOf("    Android:\n      serializedVersion: 2\n", StringComparison.Ordinal);
            int idxSwitch = rewritten.IndexOf("    Nintendo Switch:\n      serializedVersion: 2\n", StringComparison.Ordinal);
            int idxIphone = rewritten.IndexOf("    iPhone:\n      serializedVersion: 2\n", StringComparison.Ordinal);
            Assert.True(idxAndroid > 0 && idxSwitch > idxAndroid && idxIphone > idxSwitch);

            // Clear overrides restores {}
            Assert.True(a.ClearSampleSettingOverride("Android"));
            Assert.False(a.ClearSampleSettingOverride("Android"));
            Assert.True(a.ClearSampleSettingOverride(BuildTargetGroup.Switch));
            Assert.True(a.Internal_ClearSampleSettingOverride("iPhone"));
            Assert.False(a.ClearSampleSettingOverride("Default"));
            string cleared = ImporterMeta.Rewritten(rewritten, "AudioImporter", a.m_Settings, a.SavedSettings(), ("", "", ""), "", unwritten);
            Assert.NotNull(cleared);
            Assert.Contains("  platformSettingOverrides: {}\n", cleared);

            // Legacy numeric key ("7" for Android) is readable and canonicalized on set
            string legacyMeta = SampleAudioMeta(WavGuid,
                "  platformSettingOverrides:\n" +
                "    7:\n" +
                "      loadType: 2\n" +
                "      sampleRateSetting: 2\n" +
                "      sampleRateOverride: 16000\n" +
                "      compressionFormat: 1\n" +
                "      quality: 0.4\n" +
                "      conversionMode: 0\n" +
                "      preloadAudioData: 0\n");
            var legacyA = CreateAudioImporter(legacyMeta);
            Assert.True(legacyA.ContainsSampleSettingsOverride("Android"));
            Assert.Equal(16000u, legacyA.GetOverrideSampleSettings("Android").sampleRateOverride);
        }

        [Fact]
        public void UninitializedImporters_ThrowNullReferenceException_And_UnmeasuredRelease_LogsNotImplemented()
        {
            using (TestRelease.Pin("6000.0.71f1"))
            {
                var bareModel = new ModelImporter();
                Assert.Throws<NullReferenceException>(() => { var v = bareModel.materialLocation; return v; });
                Assert.Throws<NullReferenceException>(() => { var v = bareModel.meshOptimizationFlags; return v; });
                Assert.Throws<NullReferenceException>(() => { var v = bareModel.sourceAvatar; return v; });
                Assert.Throws<NullReferenceException>(() => bareModel.ExtractTextures("Assets"));

                var bareAudio = new AudioImporter();
                Assert.Throws<NullReferenceException>(() => bareAudio.ContainsSampleSettingsOverride("Android"));
                Assert.Throws<NullReferenceException>(() => bareAudio.GetOverrideSampleSettings("Android"));
                Assert.Throws<NullReferenceException>(() => bareAudio.SetOverrideSampleSettings("Android", default));
                Assert.Throws<NullReferenceException>(() => bareAudio.ClearSampleSettingOverride("Android"));
            }

            string[] keys =
            {
                "UnityEditor.ModelImporter.materialName",
                "UnityEditor.ModelImporter.materialSearch",
                "UnityEditor.ModelImporter.materialLocation",
                "UnityEditor.ModelImporter.importVisibility",
                "UnityEditor.ModelImporter.bakeAxisConversion",
                "UnityEditor.ModelImporter.meshOptimizationFlags",
                "UnityEditor.ModelImporter.optimizeMeshPolygons",
                "UnityEditor.ModelImporter.optimizeMeshVertices",
                "UnityEditor.ModelImporter.optimizeMesh",
                "UnityEditor.ModelImporter.importTangents",
                "UnityEditor.ModelImporter.normalSmoothingAngle",
                "UnityEditor.ModelImporter.normalCalculationMode",
                "UnityEditor.ModelImporter.avatarSetup",
                "UnityEditor.ModelImporter.sourceAvatar",
                "UnityEditor.ModelImporter.optimizeGameObjects",
                "UnityEditor.ModelImporter.importConstraints",
                "UnityEditor.ModelImporter.indexFormat",
                "UnityEditor.ModelImporter.keepQuads",
                "UnityEditor.ModelImporter.weldVertices",
                "UnityEditor.ModelImporter.swapUVChannels",
                "UnityEditor.ModelImporter.ExtractTextures",
                "UnityEditor.AudioImporter.ContainsSampleSettingsOverride",
                "UnityEditor.AudioImporter.GetOverrideSampleSettings",
                "UnityEditor.AudioImporter.SetOverrideSampleSettings",
                "UnityEditor.AudioImporter.ClearSampleSettingOverride",
            };
            foreach (var k in keys) Stubs.Forget(k);
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new TestLogCapture();
            Debug.unityLogger.logHandler = capture;
            try
            {
                using var release = TestRelease.Pin(TestRelease.Unmeasured);
                var m = CreateModelImporter();
                var a = CreateAudioImporter();
                _ = m.materialName;
                _ = m.materialSearch;
                _ = m.materialLocation;
                _ = m.importVisibility;
                _ = m.bakeAxisConversion;
                _ = m.meshOptimizationFlags;
                _ = m.optimizeMeshPolygons;
                _ = m.optimizeMeshVertices;
                _ = m.optimizeMesh;
                _ = m.importTangents;
                _ = m.normalSmoothingAngle;
                _ = m.normalCalculationMode;
                _ = m.avatarSetup;
                _ = m.sourceAvatar;
                _ = m.optimizeGameObjects;
                _ = m.importConstraints;
                _ = m.indexFormat;
                _ = m.keepQuads;
                _ = m.weldVertices;
                _ = m.swapUVChannels;
                _ = m.ExtractTextures("Assets");
                _ = a.ContainsSampleSettingsOverride("Android");
                _ = a.GetOverrideSampleSettings("Android");
                _ = a.SetOverrideSampleSettings("Android", default);
                _ = a.ClearSampleSettingOverride("Android");

                foreach (var k in keys)
                    Assert.Contains(capture.Messages, msg => msg.Contains(k, StringComparison.Ordinal));
            }
            finally
            {
                foreach (var k in keys) Stubs.Forget(k);
                Debug.unityLogger.logHandler = prevHandler;
            }
        }

        sealed class TestLogCapture : ILogHandler
        {
            internal readonly List<string> Messages = new List<string>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Messages.Add(args != null && args.Length > 0 ? string.Format(format, args) : format);
            public void LogException(Exception exception, Object context) =>
                Messages.Add(exception?.ToString() ?? "");
        }
    }
}
