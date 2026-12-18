using System;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditorInternal;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    public class AssetPostprocessorParityTests
    {
        [Fact]
        public void CameraAndLightDescriptionsExposeTypedPropertiesAndValidateArguments()
        {
            using var doc = JsonDocument.Parse(
                "{\"floats\":[[\"NearPlane\",50.0],[\"FocalLength\",35.0]]," +
                "\"ints\":[[\"GateFit\",1],[\"CameraProjectionType\",0]]," +
                "\"vectors\":[[\"InterestPosition\",[0,0,-10,1]]]," +
                "\"strings\":[[\"Tag\",\"main\"]]}");
            var store = NodeDescriptionStore.FromJson(doc.RootElement);
            using var cam = new CameraDescription(store);
            using var light = new LightDescription(store);

            Assert.True(cam.TryGetProperty("NearPlane", out float near));
            Assert.Equal(50f, near);
            Assert.True(cam.TryGetProperty("GateFit", out int gate));
            Assert.Equal(1, gate);
            Assert.True(cam.TryGetProperty("InterestPosition", out Vector4 interest));
            Assert.Equal(new Vector4(0, 0, -10, 1), interest);
            Assert.True(cam.TryGetProperty("Tag", out string tag));
            Assert.Equal("main", tag);

            Assert.False(cam.TryGetProperty("Missing", out float _));
            Assert.False(cam.TryGetProperty(null, out int _));
            Assert.False(light.HasAnimationCurve("Intensity"));
            Assert.False(light.HasAnimationCurveInClip("Take001", "Intensity"));
            Assert.False(light.TryGetAnimationCurve("Take001", "Intensity", out var curve));
            Assert.Null(curve);

            var names = new List<string> { "stale" };
            cam.GetFloatPropertyNames(names);
            Assert.Equal(new[] { "NearPlane", "FocalLength" }, names);
            light.GetIntPropertyNames(names);
            Assert.Equal(new[] { "GateFit", "CameraProjectionType" }, names);
            light.GetVector4PropertyNames(names);
            Assert.Equal(new[] { "InterestPosition" }, names);
            cam.GetStringPropertyNames(names);
            Assert.Equal(new[] { "Tag" }, names);

            Assert.Throws<ArgumentNullException>(() => cam.GetFloatPropertyNames(null));
            Assert.Throws<ArgumentNullException>(() => light.GetIntPropertyNames(null));
        }

        [Fact]
        public void ModelImporterClipAnimationRoundTripsThroughYamlNode()
        {
            var clip = new ModelImporterClipAnimation
            {
                name = "RenamedClip",
                takeName = "Take001",
                firstFrame = 2f,
                lastFrame = 28f,
                loopTime = true,
                loopPose = true,
                lockRootRotation = true,
                keepOriginalPositionY = false,
                mirror = true,
                wrapMode = WrapMode.Loop,
                events = new[]
                {
                    new AnimationEvent
                    {
                        time = 0.5f,
                        functionName = "OnStep",
                        stringParameter = "left",
                        floatParameter = 1.5f,
                        intParameter = 3,
                    },
                },
            };

            var roundTripped = ModelImporterClipAnimation.FromNode(clip.ToNode());
            Assert.True(clip.Equals(roundTripped));
            Assert.Equal(clip.GetHashCode(), roundTripped.GetHashCode());
            Assert.Single(roundTripped.events);
            Assert.Equal("OnStep", roundTripped.events[0].functionName);
            Assert.Equal("left", roundTripped.events[0].stringParameter);
            Assert.Equal(1.5f, roundTripped.events[0].floatParameter);
            Assert.Equal(3, roundTripped.events[0].intParameter);
        }

        [Fact]
        public void UnityYamlTextParsesBlockSequenceAfterKeyWithTrailingSpace()
        {
            const string yaml =
                "fileFormatVersion: 2\n" +
                "guid: 22222222222222222222222222220003\n" +
                "ModelImporter:\n" +
                "  animations:\n" +
                "    extraUserProperties: \n" +
                "    - animWeight\n" +
                "    clipAnimations: []\n" +
                "    isReadable: 0\n" +
                "  userData: \n";
            var root = UnityYamlText.ParseTopLevel(yaml);
            var mi = root.Get("ModelImporter");
            Assert.NotNull(mi);
            var anim = mi.Get("animations");
            Assert.NotNull(anim);
            var extra = anim.Get("extraUserProperties");
            Assert.NotNull(extra);
            Assert.Equal(YKind.Seq, extra.Kind);
            Assert.Single(extra.Items);
            Assert.Equal("animWeight", extra.Items[0].Text);
            Assert.NotNull(anim.Get("clipAnimations"));
            Assert.NotNull(mi.Get("userData"));
        }

        [Fact]
        public void PackageManifestImporterResolvesFromMeta()
        {
            var body = new YNode
            {
                Kind = YKind.Map,
                Keys = new[] { "userData" },
                Values = new[] { YNode.MakeScalar("pkg-data") },
            };
            var importer = AssetImporter.FromMeta(
                "Packages/com.unbound.testpkg/package.json",
                "0123456789abcdef0123456789abcdef",
                "PackageManifestImporter",
                body);
            Assert.IsType<PackageManifestImporter>(importer);
            Assert.Equal("pkg-data", importer.userData);
        }

        [Fact]
        public void UserDataChangeMarksImporterOnlyWhenValueDiffers()
        {
            using (TestRelease.Pin("6000.0.71f1"))
            {
                var body = new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "userData" },
                    Values = new[] { YNode.MakeScalar("initial") },
                };
                var importer = AssetImporter.FromMeta(
                    "Assets/Misc/Mat.mat",
                    "fedcba9876543210fedcba9876543210",
                    "NativeFormatImporter",
                    body);
                Assert.False(importer.m_UserDataChanged);
                importer.userData = "initial";
                Assert.False(importer.m_UserDataChanged);
                importer.userData = "updated";
                Assert.True(importer.m_UserDataChanged);

                const string metaText =
                    "fileFormatVersion: 2\n" +
                    "guid: fedcba9876543210fedcba9876543210\n" +
                    "NativeFormatImporter:\n" +
                    "  externalObjects: {}\n" +
                    "  mainObjectFileID: 2100000\n" +
                    "  userData: initial\n" +
                    "  assetBundleName: \n" +
                    "  assetBundleVariant: \n";
                var unwritten = new List<string>();
                var same = ImporterMeta.Rewritten(metaText, "NativeFormatImporter", importer.m_Settings, null, ("initial", "", ""), "", unwritten);
                Assert.Null(same);
                var changed = ImporterMeta.Rewritten(metaText, "NativeFormatImporter", importer.m_Settings, null, ("updated", "", ""), "", unwritten);
                Assert.NotNull(changed);
                Assert.Contains("userData: updated", changed);
            }
        }

        class LayeredTextureHook : AssetPostprocessor
        {
            internal static bool SawArray;
            internal static bool SawArrayReadable;
            internal static bool SawVolume;
            internal static bool SawVolumeReadable;

            void OnPostprocessTexture2DArray(Texture2DArray tex)
            {
                SawArray = true;
                SawArrayReadable = tex.isReadable;
                var px = tex.GetPixels32(1);
                px[0] = new Color32(11, 22, 33, 44);
                tex.SetPixels32(px, 1);
                tex.filterMode = FilterMode.Point;
                tex.wrapModeW = TextureWrapMode.Clamp;
            }

            void OnPostprocessTexture3D(Texture3D tex)
            {
                SawVolume = true;
                SawVolumeReadable = tex.isReadable;
                tex.SetPixel(0, 0, 1, new Color32(55, 66, 77, 88));
                tex.filterMode = FilterMode.Point;
                tex.wrapModeW = TextureWrapMode.Clamp;
            }
        }

        [Fact]
        public void LayeredTexturePostprocessorsMutatePixelsRestoreReadabilityAndRespectReleaseFamily()
        {
            var arrMethod = typeof(LayeredTextureHook).GetMethod("OnPostprocessTexture2DArray",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var volMethod = typeof(LayeredTextureHook).GetMethod("OnPostprocessTexture3D",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var arrHooks = new List<(int, Type, System.Reflection.MethodInfo)> { (0, typeof(LayeredTextureHook), arrMethod) };
            var volHooks = new List<(int, Type, System.Reflection.MethodInfo)> { (0, typeof(LayeredTextureHook), volMethod) };

            using (AssetPostprocessing.HooksForTests("OnPostprocessTexture2DArray", arrHooks))
            using (AssetPostprocessing.HooksForTests("OnPostprocessTexture3D", volHooks))
            {
                using (TestRelease.Pin("6000.0.71f1"))
                {
                    LayeredTextureHook.SawArray = LayeredTextureHook.SawArrayReadable = false;
                    var arrReadable = new Texture2DArray(2, 2, 2, TextureFormat.RGBA32, false);
                    AssetPostprocessing.PostprocessTexture2DArray("Assets/ArrR.png", arrReadable);
                    Assert.True(LayeredTextureHook.SawArray);
                    Assert.True(LayeredTextureHook.SawArrayReadable);
                    Assert.True(arrReadable.isReadable);
                    Assert.Equal(FilterMode.Point, arrReadable.filterMode);
                    Assert.Equal(TextureWrapMode.Clamp, arrReadable.wrapModeW);
                    Assert.Equal(new Color32(11, 22, 33, 44), arrReadable.GetPixels32(1)[0]);

                    // Unreadable control: readable during callback, restored to false after.
                    LayeredTextureHook.SawArray = LayeredTextureHook.SawArrayReadable = false;
                    var arrUnreadable = new Texture2DArray(2, 2, 2, TextureFormat.RGBA32, false);
                    arrUnreadable.m_Readable = false;
                    AssetPostprocessing.PostprocessTexture2DArray("Assets/ArrU.png", arrUnreadable);
                    Assert.True(LayeredTextureHook.SawArray);
                    Assert.True(LayeredTextureHook.SawArrayReadable);
                    Assert.False(arrUnreadable.isReadable);
                    Assert.Equal(FilterMode.Point, arrUnreadable.filterMode);

                    LayeredTextureHook.SawVolume = LayeredTextureHook.SawVolumeReadable = false;
                    var volUnreadable = new Texture3D(2, 2, 2, TextureFormat.RGBA32, false);
                    volUnreadable.m_Readable = false;
                    AssetPostprocessing.PostprocessTexture3D("Assets/VolU.png", volUnreadable);
                    Assert.True(LayeredTextureHook.SawVolume);
                    Assert.True(LayeredTextureHook.SawVolumeReadable);
                    Assert.False(volUnreadable.isReadable);
                    Assert.Equal(FilterMode.Point, volUnreadable.filterMode);
                    Assert.Equal(TextureWrapMode.Clamp, volUnreadable.wrapModeW);
                }

                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    LayeredTextureHook.SawArray = LayeredTextureHook.SawVolume = false;
                    var arr = new Texture2DArray(2, 2, 2, TextureFormat.RGBA32, false);
                    var vol = new Texture3D(2, 2, 2, TextureFormat.RGBA32, false);
                    AssetPostprocessing.PostprocessTexture2DArray("Assets/ArrUnm.png", arr);
                    AssetPostprocessing.PostprocessTexture3D("Assets/VolUnm.png", vol);
                    Assert.False(LayeredTextureHook.SawArray);
                    Assert.False(LayeredTextureHook.SawVolume);
                }
            }
        }

        [Fact]
        public void LayeredTextureTakeImportPreservesLiveHandleAndZerosFreshHandle()
        {
            var keptArr = new Texture2DArray(2, 2, 2, TextureFormat.RGBA32, false) { m_NativeHandle = 7771UL, filterMode = FilterMode.Bilinear };
            var freshArr = new Texture2DArray(2, 2, 2, TextureFormat.RGBA32, false) { m_NativeHandle = 7771UL, filterMode = FilterMode.Point };
            keptArr.IncrementUpdateCount();
            uint beforeArr = keptArr.updateCount;
            Assert.Null(keptArr.TakeImport(freshArr));
            Assert.Equal(7771UL, keptArr.m_NativeHandle);
            Assert.Equal(0UL, freshArr.m_NativeHandle);
            Assert.Equal(FilterMode.Point, keptArr.filterMode);
            Assert.Equal(beforeArr, keptArr.updateCount);
            Object.DestroyImmediate(freshArr, true);
            Assert.Equal(7771UL, keptArr.m_NativeHandle);

            var keptVol = new Texture3D(2, 2, 2, TextureFormat.RGBA32, false) { m_NativeHandle = 8882UL, filterMode = FilterMode.Bilinear };
            var freshVol = new Texture3D(2, 2, 2, TextureFormat.RGBA32, false) { m_NativeHandle = 8882UL, filterMode = FilterMode.Point };
            keptVol.IncrementUpdateCount();
            uint beforeVol = keptVol.updateCount;
            Assert.Null(keptVol.TakeImport(freshVol));
            Assert.Equal(8882UL, keptVol.m_NativeHandle);
            Assert.Equal(0UL, freshVol.m_NativeHandle);
            Assert.Equal(FilterMode.Point, keptVol.filterMode);
            Assert.Equal(beforeVol, keptVol.updateCount);
            Object.DestroyImmediate(freshVol, true);
            Assert.Equal(8882UL, keptVol.m_NativeHandle);
        }

        [Fact]
        public void ModelImporterClipAnimationPreservesCurvesMasksAndEventObjectRefs()
        {
            const string clipYaml =
                "serializedVersion: 16\n" +
                "name: Walk\n" +
                "takeName: Take001\n" +
                "internalID: 12345\n" +
                "firstFrame: 0\n" +
                "lastFrame: 30\n" +
                "loopTime: 0\n" +
                "maskType: 1\n" +
                "maskSource: {fileID: 31900000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 2}\n" +
                "bodyMask: 0100000000000000\n" +
                "transformMask:\n" +
                "- path: Root/Arm\n" +
                "  weight: 0.5\n" +
                "events:\n" +
                "- time: 0.25\n" +
                "  functionName: Step\n" +
                "  data: right\n" +
                "  floatParameter: 2\n" +
                "  intParameter: 7\n" +
                "  messageOptions: 0\n" +
                "  objectReferenceParameter: {fileID: 2800000, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 2}\n" +
                "curves:\n" +
                "- name: CustomParam\n" +
                "  curve:\n" +
                "    serializedVersion: 2\n" +
                "    curve:\n" +
                "    - serializedVersion: 3\n" +
                "      time: 0\n" +
                "      value: 1\n" +
                "      inSlope: 0\n" +
                "      outSlope: 2\n" +
                "      tangentMode: 0\n" +
                "      weightedMode: 0\n" +
                "      inWeight: 0.33333334\n" +
                "      outWeight: 0.33333334\n" +
                "    - serializedVersion: 3\n" +
                "      time: 1\n" +
                "      value: 3\n" +
                "      inSlope: 2\n" +
                "      outSlope: 0\n" +
                "      tangentMode: 0\n" +
                "      weightedMode: 0\n" +
                "      inWeight: 0.33333334\n" +
                "      outWeight: 0.33333334\n" +
                "    preInfinity: 2\n" +
                "    postInfinity: 2\n" +
                "    rotationOrder: 4\n";
            var source = UnityYamlText.ParseTopLevel(clipYaml).ToNode();
            var parsed = ModelImporterClipAnimation.FromNode(source);
            parsed.loopTime = true;
            var serialized = parsed.ToNode();

            Assert.Equal("1", serialized.Get("loopTime")?.Scalar);
            Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", serialized.Get("maskSource")?.Get("guid")?.Scalar);
            Assert.Equal("31900000", serialized.Get("maskSource")?.Get("fileID")?.Scalar);
            Assert.Equal("0100000000000000", serialized.Get("bodyMask")?.Scalar);
            Assert.Single(serialized.Get("transformMask")?.Seq() ?? Array.Empty<YNode>());
            Assert.Equal("Root/Arm", serialized.Get("transformMask").Items[0].Get("path")?.Scalar);
            Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", serialized.Get("events").Items[0].Get("objectReferenceParameter")?.Get("guid")?.Scalar);
            var curveEntry = Assert.Single(serialized.Get("curves")?.Seq() ?? Array.Empty<YNode>());
            Assert.Equal("CustomParam", curveEntry.Get("name")?.Scalar);
            Assert.Equal(2, curveEntry.Get("curve")?.Get("curve")?.Items.Length);
            Assert.Equal("3", curveEntry.Get("curve").Get("curve").Items[1].Get("value")?.Scalar);
        }

        [Fact]
        public void SliceKeyframesTrimsAndTimeShiftsSplitClips()
        {
            var keys = new[]
            {
                new Keyframe(0f, 0f, 0f, 2f),
                new Keyframe(0.5f, 1f, 2f, -1f),
                new Keyframe(1f, 0.5f, -1f, 0f),
            };
            var sliced = HierarchyPostprocessing.SliceKeyframes(keys, 0.25f, 0.75f);
            Assert.Equal(3, sliced.Length);
            Assert.Equal(0f, sliced[0].time, 4);
            Assert.Equal(0.5f, sliced[0].value, 4);
            Assert.Equal(0.25f, sliced[1].time, 4);
            Assert.Equal(1f, sliced[1].value, 4);
            Assert.Equal(0.5f, sliced[2].time, 4);
            Assert.Equal(0.75f, sliced[2].value, 4);
        }

        [Fact]
        public void ShaderIncludeMetaStartingWithTextScriptImporterPersistsUserData()
        {
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-cginc-" + Guid.NewGuid().ToString("N"));
            var assetsDir = System.IO.Path.Combine(tmp, "Assets");
            System.IO.Directory.CreateDirectory(assetsDir);
            var cgincPath = System.IO.Path.Combine(assetsDir, "Legacy.cginc");
            var metaPath = cgincPath + ".meta";
            const string initialMeta =
                "fileFormatVersion: 2\n" +
                "guid: 11111111111111111111111111110099\n" +
                "TextScriptImporter:\n" +
                "  externalObjects: {}\n" +
                "  userData: \n" +
                "  assetBundleName: \n" +
                "  assetBundleVariant: \n";
            System.IO.File.WriteAllText(cgincPath, "float f(float x) { return x; }\n");
            System.IO.File.WriteAllText(metaPath, initialMeta);
            var prevProject = ProjectInfo.ProjectPath;
            try
            {
                using (TestRelease.Pin("6000.0.71f1"))
                {
                    ProjectInfo.ProjectPath = tmp;
                    AssetDatabase.SetRootsForTests(("Assets", true));
                    var body = UnityYamlText.ParseTopLevel(initialMeta).Get("TextScriptImporter").ToNode();
                    var importer = AssetImporter.FromMeta("Assets/Legacy.cginc", "11111111111111111111111111110099", "ShaderIncludeImporter", body);
                    importer.m_MetaSectionName = "TextScriptImporter";
                    Assert.IsType<ShaderIncludeImporter>(importer);
                    importer.userData = "cginc-updated";
                    Assert.True(ImporterMeta.Write(importer));
                    Assert.Contains("userData: cginc-updated", System.IO.File.ReadAllText(metaPath));
                }
            }
            finally
            {
                AssetDatabase.SetRootsForTests(null);
                ProjectInfo.ProjectPath = prevProject;
                try { System.IO.Directory.Delete(tmp, true); } catch (Exception) { }
            }
        }

        [Fact]
        public void BareModelImporterClipAnimationMatchesUnityDefaultsAndSerializesSafely()
        {
            var clip = new ModelImporterClipAnimation();
            Assert.Null(clip.name);
            Assert.Null(clip.takeName);
            Assert.False(clip.keepOriginalPositionY);
            Assert.Equal(ClipAnimationMaskType.None, clip.maskType);
            Assert.Null(clip.curves);
            Assert.Throws<ArgumentNullException>(() => _ = clip.events);

            var node = clip.ToNode();
            Assert.Equal("0", node.Get("keepOriginalPositionY")?.Scalar);
            Assert.Equal("3", node.Get("maskType")?.Scalar);
            Assert.Empty(node.Get("events")?.Items ?? Array.Empty<YNode>());
            Assert.Empty(node.Get("curves")?.Items ?? Array.Empty<YNode>());
        }

        [Fact]
        public void ClipAnimationReplacingEventsDoesNotResurrectStaleObjectRef()
        {
            const string yaml =
                "name: Take001\n" +
                "takeName: Take001\n" +
                "events:\n" +
                "  - time: 0.2\n" +
                "    functionName: OldEvent\n" +
                "    data: \n" +
                "    floatParameter: 0\n" +
                "    intParameter: 0\n" +
                "    messageOptions: 0\n" +
                "    objectReferenceParameter: {fileID: 11400000, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 2}\n";
            var clip = ModelImporterClipAnimation.FromNode(UnityYamlText.ParseTopLevel(yaml).ToNode());
            // Replacing events with a new instance (and a null slot) must not inherit the old ObjectRef.
            clip.events = new AnimationEvent[]
            {
                new AnimationEvent { time = 0.5f, functionName = "NewEvent" },
                null,
            };
            var serialized = clip.ToNode();
            var ev = Assert.Single(serialized.Get("events")?.Seq() ?? Array.Empty<YNode>());
            Assert.Equal("NewEvent", ev.Get("functionName")?.Scalar);
            Assert.Equal("0", ev.Get("objectReferenceParameter")?.Get("fileID")?.Scalar);
            Assert.Null(ev.Get("objectReferenceParameter")?.Get("guid"));
        }
    }
}
