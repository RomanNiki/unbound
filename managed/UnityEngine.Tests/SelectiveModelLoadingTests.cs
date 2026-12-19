using System;
using System.Collections.Generic;
using System.Linq;
using Unbound.Runtime;
using UnityEditor.Animations;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("EngineState")]
    public class SelectiveModelLoadingTests
    {
        static List<YDocument> BuildSyntheticModelDocs(long rootGoId, long transformId, long meshFilterId, long meshId, long clipId)
        {
            var goBody = YNode.MakeMap(
                ("m_Name", YNode.MakeScalar("ModelRoot")),
                ("m_IsActive", YNode.MakeScalar("1")),
                ("m_Layer", YNode.MakeScalar("0")),
                ("m_TagString", YNode.MakeScalar("Untagged")),
                ("m_Component", new YNode
                {
                    Kind = YKind.Seq,
                    Items = new[]
                    {
                        YNode.MakeMap(("component", YNode.MakeMap(("fileID", YNode.MakeScalar(transformId.ToString()))))),
                        YNode.MakeMap(("component", YNode.MakeMap(("fileID", YNode.MakeScalar(meshFilterId.ToString()))))),
                    },
                }));
            var trBody = YNode.MakeMap(
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(rootGoId.ToString())))),
                ("m_Father", YNode.MakeMap(("fileID", YNode.MakeScalar("0")))),
                ("m_Children", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() }),
                ("m_LocalPosition", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("0")), ("z", YNode.MakeScalar("0")))),
                ("m_LocalRotation", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("0")), ("z", YNode.MakeScalar("0")), ("w", YNode.MakeScalar("1")))),
                ("m_LocalScale", YNode.MakeMap(("x", YNode.MakeScalar("1")), ("y", YNode.MakeScalar("1")), ("z", YNode.MakeScalar("1")))));
            var mfBody = YNode.MakeMap(
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(rootGoId.ToString())))),
                ("m_Mesh", YNode.MakeMap(("fileID", YNode.MakeScalar(meshId.ToString())))));
            var meshBody = YNode.MakeMap(
                ("m_Name", YNode.MakeScalar("RoadMesh")),
                ("m_UnboundModel", YNode.MakeScalar("11111111111111111111111111111111")),
                ("m_UnboundMesh", YNode.MakeScalar("0")),
                ("m_UnboundDeferred", YNode.MakeScalar("1")),
                ("m_UnboundVertexCount", YNode.MakeScalar("3")),
                ("m_UnboundChannels", YNode.MakeScalar("0")));
            var clipBody = YNode.MakeMap(
                ("m_Name", YNode.MakeScalar("IdleClip")),
                ("m_SampleRate", YNode.MakeScalar("30")));
            return new List<YDocument>
            {
                new YDocument { ClassId = 1, FileId = rootGoId, TypeName = "GameObject", Body = goBody },
                new YDocument { ClassId = 4, FileId = transformId, TypeName = "Transform", Body = trBody },
                new YDocument { ClassId = 33, FileId = meshFilterId, TypeName = "MeshFilter", Body = mfBody },
                new YDocument { ClassId = 43, FileId = meshId, TypeName = "Mesh", Body = meshBody },
                new YDocument { ClassId = 74, FileId = clipId, TypeName = "AnimationClip", Body = clipBody },
            };
        }

        [Fact]
        public void SelectiveModelSubAssetLoadSkipsHierarchyAndUpgradesInPlace()
        {
            const string guid = "11111111111111111111111111111111";
            const long rootGoId = 919132149155446097;
            const long transformId = 400000;
            const long meshFilterId = 3300000;
            const long meshId = 4300000;
            const long clipId = 7400000;

            var allDocs = BuildSyntheticModelDocs(rootGoId, transformId, meshFilterId, meshId, clipId);
            int fullCalls = 0;
            int subdocCalls = 0;

            var prevInfoOverride = AssetDatabaseRuntime.InfoOverride;
            var prevDocOverride = Native.DocumentLoaderOverride;
            var prevCallOverride = Native.CallOverride;
            try
            {
                AssetDatabaseRuntime.Clear();
                AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = guid,
                        Path = "Assets/Models/Road.fbx",
                        Kind = "model",
                        MainFileId = rootGoId,
                    }
                    : null;
                Native.CallOverride = (method, _) => method == "model-messages" ? "{\"errors\":[],\"warnings\":[]}" : "{}";
                Native.DocumentLoaderOverride = key =>
                {
                    if (key.StartsWith("subdoc:", StringComparison.Ordinal))
                    {
                        subdocCalls++;
                        var rest = key.Substring("subdoc:".Length);
                        int colon = rest.IndexOf(':');
                        long fid = long.Parse(rest.Substring(0, colon));
                        var match = allDocs.FirstOrDefault(d => d.FileId == fid && (d.ClassId == 43 || d.ClassId == 74 || d.ClassId == 21));
                        return match != null ? new List<YDocument> { match } : new List<YDocument>();
                    }
                    if (string.Equals(key, guid, StringComparison.OrdinalIgnoreCase))
                    {
                        fullCalls++;
                        return allDocs;
                    }
                    return null;
                };

                // 1. Loading Mesh sub-asset uses subdoc fast path and does not hydrate the model hierarchy.
                var mesh = AssetDatabaseRuntime.Load(guid, meshId, typeof(Mesh)) as Mesh;
                Assert.NotNull(mesh);
                Assert.Equal("RoadMesh", mesh.name);
                Assert.Equal(1, subdocCalls);
                Assert.Equal(0, fullCalls);
                var loadedFile = AssetDatabaseRuntime.LoadedOrNull(guid);
                Assert.NotNull(loadedFile);
                Assert.True(loadedFile.HasDeferredModelHierarchy);
                Assert.Single(loadedFile.Objects);
                int meshInstanceId = mesh.GetInstanceID();

                // 2. Loading AnimationClip sub-asset from the same model also uses subdoc fast path.
                var clip = AssetDatabaseRuntime.Load(guid, clipId, typeof(AnimationClip)) as AnimationClip;
                Assert.NotNull(clip);
                Assert.Equal("IdleClip", clip.name);
                Assert.Equal(2, subdocCalls);
                Assert.Equal(0, fullCalls);
                Assert.True(loadedFile.HasDeferredModelHierarchy);
                int clipInstanceId = clip.GetInstanceID();

                // 3. Loading the root GameObject upgrades the file in place while preserving sub-asset identities.
                var rootGo = AssetDatabaseRuntime.LoadMain(guid, typeof(GameObject)) as GameObject;
                Assert.NotNull(rootGo);
                Assert.Equal("ModelRoot", rootGo.name);
                Assert.Equal(1, fullCalls);
                Assert.False(loadedFile.HasDeferredModelHierarchy);
                var mf = rootGo.GetComponent<MeshFilter>();
                Assert.NotNull(mf);
                Assert.Same(mesh, mf.sharedMesh);
                Assert.Equal(meshInstanceId, mf.sharedMesh.GetInstanceID());
                Assert.Same(clip, AssetDatabaseRuntime.Load(guid, clipId, typeof(AnimationClip)));
                Assert.Equal(clipInstanceId, AssetDatabaseRuntime.Load(guid, clipId, typeof(AnimationClip)).GetInstanceID());
            }
            finally
            {
                Native.DocumentLoaderOverride = prevDocOverride;
                Native.CallOverride = prevCallOverride;
                AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                AssetDatabaseRuntime.Clear();
            }
        }

        // Standard humanoid skeleton node layout used by both synthetic model documents and live test rigs.
        static readonly (string Name, string Parent, Vector3 Pos)[] s_HumanRigNodes =
        {
            ("CharacterRoot", null, Vector3.zero),
            ("Hips", "CharacterRoot", new Vector3(0f, 0.96f, 0f)),
            ("Spine", "Hips", new Vector3(0f, 0.12f, 0f)),
            ("Chest", "Spine", new Vector3(0f, 0.14f, 0f)),
            ("UpperChest", "Chest", new Vector3(0f, 0.14f, 0f)),
            ("Neck", "UpperChest", new Vector3(0f, 0.10f, 0f)),
            ("Head", "Neck", new Vector3(0f, 0.10f, 0f)),
            ("HeadEnd", "Head", new Vector3(0f, 0.16f, 0f)),
            ("LeftUpperLeg", "Hips", new Vector3(-0.10f, -0.04f, 0f)),
            ("LeftLowerLeg", "LeftUpperLeg", new Vector3(0f, -0.42f, 0f)),
            ("LeftFoot", "LeftLowerLeg", new Vector3(0f, -0.40f, 0f)),
            ("LeftToes", "LeftFoot", new Vector3(0f, -0.10f, 0.14f)),
            ("RightUpperLeg", "Hips", new Vector3(0.10f, -0.04f, 0f)),
            ("RightLowerLeg", "RightUpperLeg", new Vector3(0f, -0.42f, 0f)),
            ("RightFoot", "RightLowerLeg", new Vector3(0f, -0.40f, 0f)),
            ("RightToes", "RightFoot", new Vector3(0f, -0.10f, 0.14f)),
            ("LeftShoulder", "UpperChest", new Vector3(-0.08f, 0.06f, 0f)),
            ("LeftUpperArm", "LeftShoulder", new Vector3(-0.10f, 0f, 0f)),
            ("LeftLowerArm", "LeftUpperArm", new Vector3(-0.26f, 0f, 0f)),
            ("LeftHand", "LeftLowerArm", new Vector3(-0.24f, 0f, 0f)),
            ("LeftHandTip", "LeftHand", new Vector3(-0.10f, 0f, 0f)),
            ("RightShoulder", "UpperChest", new Vector3(0.08f, 0.06f, 0f)),
            ("RightUpperArm", "RightShoulder", new Vector3(0.10f, 0f, 0f)),
            ("RightLowerArm", "RightUpperArm", new Vector3(0.26f, 0f, 0f)),
            ("RightHand", "RightLowerArm", new Vector3(0.24f, 0f, 0f)),
            ("RightHandTip", "RightHand", new Vector3(0.10f, 0f, 0f)),
        };

        static GameObject BuildLiveHumanRig(out Dictionary<string, Transform> bones, out Transform handProp)
        {
            bones = new Dictionary<string, Transform>(s_HumanRigNodes.Length);
            GameObject root = null;
            foreach (var (name, parent, pos) in s_HumanRigNodes)
            {
                var go = new GameObject(name);
                if (parent == null)
                    root = go;
                else
                    go.transform.SetParent(bones[parent], false);
                go.transform.localPosition = pos;
                go.transform.localRotation = Quaternion.identity;
                bones[name] = go.transform;
            }
            var propGo = new GameObject("HandProp");
            propGo.transform.SetParent(bones["RightHand"], false);
            propGo.transform.localPosition = new Vector3(0.06f, 0.03f, -0.16f);
            handProp = propGo.transform;
            return root;
        }

        static List<YDocument> BuildSyntheticHumanoidModelDocs(
            string modelGuid,
            long rootGoId,
            long meshId,
            long avatarId,
            long localHumanClipId,
            long inlineAvatarClipId)
        {
            var docs = new List<YDocument>();
            var goIds = new Dictionary<string, long>();
            var trIds = new Dictionary<string, long>();
            var childIds = new Dictionary<string, List<long>>();
            for (int i = 0; i < s_HumanRigNodes.Length; i++)
            {
                string name = s_HumanRigNodes[i].Name;
                goIds[name] = i == 0 ? rootGoId : 100000 + i;
                trIds[name] = 400000 + i;
                childIds[name] = new List<long>();
            }
            foreach (var (name, parent, _) in s_HumanRigNodes)
                if (parent != null) childIds[parent].Add(trIds[name]);

            foreach (var (name, parent, pos) in s_HumanRigNodes)
            {
                long goId = goIds[name];
                long trId = trIds[name];
                docs.Add(new YDocument
                {
                    ClassId = 1,
                    FileId = goId,
                    TypeName = "GameObject",
                    Body = YNode.MakeMap(
                        ("m_Name", YNode.MakeScalar(name)),
                        ("m_IsActive", YNode.MakeScalar("1")),
                        ("m_Layer", YNode.MakeScalar("0")),
                        ("m_TagString", YNode.MakeScalar("Untagged")),
                        ("m_Component", new YNode
                        {
                            Kind = YKind.Seq,
                            Items = new[]
                            {
                                YNode.MakeMap(("component", YNode.MakeMap(("fileID", YNode.MakeScalar(trId.ToString()))))),
                            },
                        })),
                });
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                docs.Add(new YDocument
                {
                    ClassId = 4,
                    FileId = trId,
                    TypeName = "Transform",
                    Body = YNode.MakeMap(
                        ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(goId.ToString())))),
                        ("m_Father", YNode.MakeMap(("fileID", YNode.MakeScalar(parent != null ? trIds[parent].ToString() : "0")))),
                        ("m_Children", new YNode
                        {
                            Kind = YKind.Seq,
                            Items = childIds[name].Select(cid => YNode.MakeMap(("fileID", YNode.MakeScalar(cid.ToString())))).ToArray(),
                        }),
                        ("m_LocalPosition", YNode.MakeMap(
                            ("x", YNode.MakeScalar(pos.x.ToString(inv))),
                            ("y", YNode.MakeScalar(pos.y.ToString(inv))),
                            ("z", YNode.MakeScalar(pos.z.ToString(inv))))),
                        ("m_LocalRotation", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("0")), ("z", YNode.MakeScalar("0")), ("w", YNode.MakeScalar("1")))),
                        ("m_LocalScale", YNode.MakeMap(("x", YNode.MakeScalar("1")), ("y", YNode.MakeScalar("1")), ("z", YNode.MakeScalar("1"))))),
                });
            }

            docs.Add(new YDocument
            {
                ClassId = 43,
                FileId = meshId,
                TypeName = "Mesh",
                Body = YNode.MakeMap(
                    ("m_Name", YNode.MakeScalar("CharacterMesh")),
                    ("m_UnboundModel", YNode.MakeScalar(modelGuid)),
                    ("m_UnboundMesh", YNode.MakeScalar("0")),
                    ("m_UnboundDeferred", YNode.MakeScalar("1")),
                    ("m_UnboundVertexCount", YNode.MakeScalar("3")),
                    ("m_UnboundChannels", YNode.MakeScalar("0"))),
            });

            var skeletonOrderNode = new YNode
            {
                Kind = YKind.Seq,
                Items = s_HumanRigNodes.Select(n => YNode.MakeMap(("fileID", YNode.MakeScalar(trIds[n.Name].ToString())))).ToArray(),
            };
            var emptyDescNode = YNode.MakeMap(
                ("human", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() }),
                ("skeleton", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() }));

            if (avatarId != 0)
            {
                docs.Add(new YDocument
                {
                    ClassId = 90,
                    FileId = avatarId,
                    TypeName = "Avatar",
                    Body = YNode.MakeMap(
                        ("m_Name", YNode.MakeScalar("CharacterAvatar")),
                        ("m_UnboundRoot", YNode.MakeMap(("fileID", YNode.MakeScalar(rootGoId.ToString())))),
                        ("m_UnboundSkeletonOrder", skeletonOrderNode),
                        ("m_UnboundHumanDescription", emptyDescNode),
                        ("m_UnboundAutoGenerateAvatarMapping", YNode.MakeScalar("1"))),
                });
            }

            static YNode MakeArmRotationClipBody(string clipName, long localHumanAvatarId, YNode inlineClipAvatar)
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var q = Quaternion.Euler(0f, 0f, -55f);
                YNode QuatVal(Quaternion v) => YNode.MakeMap(
                    ("x", YNode.MakeScalar(v.x.ToString(inv))),
                    ("y", YNode.MakeScalar(v.y.ToString(inv))),
                    ("z", YNode.MakeScalar(v.z.ToString(inv))),
                    ("w", YNode.MakeScalar(v.w.ToString(inv))));
                var zero4 = YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("0")), ("z", YNode.MakeScalar("0")), ("w", YNode.MakeScalar("0")));
                YNode Key(float t, Quaternion v) => YNode.MakeMap(
                    ("serializedVersion", YNode.MakeScalar("3")),
                    ("time", YNode.MakeScalar(t.ToString(inv))),
                    ("value", QuatVal(v)),
                    ("inSlope", zero4),
                    ("outSlope", zero4));

                var rotCurve = YNode.MakeMap(
                    ("curve", YNode.MakeMap(
                        ("serializedVersion", YNode.MakeScalar("2")),
                        ("m_Curve", new YNode { Kind = YKind.Seq, Items = new[] { Key(0f, q), Key(0.5f, q) } }))),
                    ("path", YNode.MakeScalar("Hips/Spine/Chest/UpperChest/RightShoulder/RightUpperArm")));

                var entries = new List<(string, YNode)>
                {
                    ("m_Name", YNode.MakeScalar(clipName)),
                    ("m_Legacy", YNode.MakeScalar("0")),
                    ("m_SampleRate", YNode.MakeScalar("30")),
                    ("m_RotationCurves", new YNode { Kind = YKind.Seq, Items = new[] { rotCurve } }),
                };
                if (localHumanAvatarId != 0)
                    entries.Add(("m_UnboundHumanAvatar", YNode.MakeMap(("fileID", YNode.MakeScalar(localHumanAvatarId.ToString())))));
                if (inlineClipAvatar != null)
                    entries.Add(("m_UnboundClipAvatar", inlineClipAvatar));
                return YNode.MakeMap(entries.ToArray());
            }

            if (localHumanClipId != 0)
            {
                docs.Add(new YDocument
                {
                    ClassId = 74,
                    FileId = localHumanClipId,
                    TypeName = "AnimationClip",
                    Body = MakeArmRotationClipBody("ModelHumanIdle", avatarId, null),
                });
            }

            if (inlineAvatarClipId != 0)
            {
                var required = new[]
                {
                    "Hips", "Spine", "Head",
                    "LeftUpperLeg", "LeftLowerLeg", "LeftFoot",
                    "RightUpperLeg", "RightLowerLeg", "RightFoot",
                    "LeftUpperArm", "LeftLowerArm", "LeftHand",
                    "RightUpperArm", "RightLowerArm", "RightHand",
                };
                var explicitHumanDesc = YNode.MakeMap(
                    ("human", new YNode
                    {
                        Kind = YKind.Seq,
                        Items = required.Select(b => YNode.MakeMap(
                            ("boneName", YNode.MakeScalar(b)),
                            ("humanName", YNode.MakeScalar(b)))).ToArray(),
                    }),
                    ("skeleton", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() }));
                var inlineAvatar = YNode.MakeMap(
                    ("m_Name", YNode.MakeScalar("InlineClipAvatar")),
                    ("m_UnboundRoot", YNode.MakeMap(("fileID", YNode.MakeScalar(rootGoId.ToString())))),
                    ("m_UnboundSkeletonOrder", skeletonOrderNode),
                    ("m_UnboundHumanDescription", explicitHumanDesc),
                    ("m_UnboundAutoGenerateAvatarMapping", YNode.MakeScalar("0")));
                docs.Add(new YDocument
                {
                    ClassId = 74,
                    FileId = inlineAvatarClipId,
                    TypeName = "AnimationClip",
                    Body = MakeArmRotationClipBody("CopyFromOtherHumanIdle", 0, inlineAvatar),
                });
            }

            return docs;
        }

        static AnimationClip BuildHumanoidMusclePoseClip()
        {
            var clip = new AnimationClip { name = "CrouchHoldIdle" };
            AnimationCurve ConstCurve(float v) => new AnimationCurve(new Keyframe(0f, v), new Keyframe(1f, v));
            clip.SetCurve("", typeof(Animator), "Spine Front-Back", ConstCurve(-0.55f));
            clip.SetCurve("", typeof(Animator), "Left Arm Down-Up", ConstCurve(-0.45f));
            clip.SetCurve("", typeof(Animator), "Left Arm Front-Back", ConstCurve(0.65f));
            clip.SetCurve("", typeof(Animator), "Left Forearm Stretch", ConstCurve(-0.60f));
            clip.SetCurve("", typeof(Animator), "Right Arm Down-Up", ConstCurve(-0.45f));
            clip.SetCurve("", typeof(Animator), "Right Arm Front-Back", ConstCurve(0.65f));
            clip.SetCurve("", typeof(Animator), "Right Forearm Stretch", ConstCurve(-0.60f));
            clip.SetCurve("", typeof(Animator), "Left Upper Leg Front-Back", ConstCurve(0.40f));
            clip.SetCurve("", typeof(Animator), "Right Upper Leg Front-Back", ConstCurve(0.40f));
            return clip;
        }

        static AnimatorController BuildSingleStateController(AnimationClip clip)
        {
            var controller = new AnimatorController { name = clip.name + "Controller" };
            controller.AddLayer("Base Layer");
            controller.AddMotion(clip);
            return controller;
        }

        [Fact]
        public void HumanoidAvatarLoadedFirstFromModelAnimatesBonesOutOfTPose()
        {
            const string modelGuid = "22222222222222222222222222222222";
            const long rootGoId = 919132149155446097;
            const long meshId = 4300000;
            const long avatarId = 9000000;

            var allDocs = BuildSyntheticHumanoidModelDocs(modelGuid, rootGoId, meshId, avatarId, 0, 0);
            int fullCalls = 0;
            int subdocCalls = 0;

            var prevInfoOverride = AssetDatabaseRuntime.InfoOverride;
            var prevDocOverride = Native.DocumentLoaderOverride;
            var prevCallOverride = Native.CallOverride;
            GameObject liveRig = null;
            GameObject refRig = null;
            GameObject controlRig = null;
            Avatar refAvatar = null;
            AnimationClip muscleClip = null;
            AnimatorController controller = null;
            try
            {
                AssetDatabaseRuntime.Clear();
                AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, modelGuid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = modelGuid,
                        Path = "Assets/Models/Character.fbx",
                        Kind = "model",
                        MainFileId = rootGoId,
                    }
                    : null;
                Native.CallOverride = (method, _) => method == "model-messages" ? "{\"errors\":[],\"warnings\":[]}" : "{}";
                // Deliberately allow class 90 in the mock subdoc backend too, verifying that
                // managed Loading.cs itself never treats Avatar as a standalone sub-asset.
                Native.DocumentLoaderOverride = key =>
                {
                    if (key.StartsWith("subdoc:", StringComparison.Ordinal))
                    {
                        subdocCalls++;
                        var rest = key.Substring("subdoc:".Length);
                        int colon = rest.IndexOf(':');
                        long fid = long.Parse(rest.Substring(0, colon));
                        var match = allDocs.FirstOrDefault(d => d.FileId == fid);
                        return match != null ? new List<YDocument> { match } : new List<YDocument>();
                    }
                    if (string.Equals(key, modelGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        fullCalls++;
                        return allDocs;
                    }
                    return null;
                };

                // Load Avatar FIRST (exact prefab pattern where Animator.m_Avatar precedes Mesh refs).
                var loadedAvatar = AssetDatabaseRuntime.Load(modelGuid, avatarId, typeof(Avatar)) as Avatar;
                Assert.NotNull(loadedAvatar);
                Assert.True(loadedAvatar.isValid, "Avatar loaded first from model must be valid");
                Assert.True(loadedAvatar.isHuman, "Humanoid Avatar loaded first from model must stay isHuman == true");
                Assert.Equal(0, subdocCalls);
                Assert.Equal(1, fullCalls);

                // Also verify an untyped Object load for Avatar (when file is not loaded yet) does not corrupt Avatar.
                AssetDatabaseRuntime.Clear();
                fullCalls = 0;
                subdocCalls = 0;
                var untypedAvatar = AssetDatabaseRuntime.Load(modelGuid, avatarId, typeof(Object)) as Avatar;
                Assert.NotNull(untypedAvatar);
                Assert.True(untypedAvatar.isHuman, "Untyped load of model Avatar must still hydrate hierarchy and preserve isHuman");
                Assert.Equal(1, fullCalls);

                muscleClip = BuildHumanoidMusclePoseClip();
                controller = BuildSingleStateController(muscleClip);

                // Evaluate live character rig using the loaded model Avatar.
                liveRig = BuildLiveHumanRig(out var liveBones, out var liveHandProp);
                var bindRightUpperArmRot = liveBones["RightUpperArm"].localRotation;
                var bindLeftUpperArmRot = liveBones["LeftUpperArm"].localRotation;
                var bindRightLowerArmRot = liveBones["RightLowerArm"].localRotation;
                var bindSpineRot = liveBones["Spine"].localRotation;
                var bindHandPropWorld = liveHandProp.position;

                var liveAnimator = liveRig.AddComponent<Animator>();
                liveAnimator.avatar = untypedAvatar;
                liveAnimator.runtimeAnimatorController = controller;
                Assert.True(liveAnimator.isHuman);
                liveAnimator.Update(0.1f);

                // Evaluate reference rig using a directly built Avatar from a full hierarchy.
                refRig = BuildLiveHumanRig(out var refBones, out var refHandProp);
                refAvatar = AvatarBuilder.BuildHumanAvatar(refRig, untypedAvatar.humanDescription);
                var refAnimator = refRig.AddComponent<Animator>();
                refAnimator.avatar = refAvatar;
                refAnimator.runtimeAnimatorController = controller;
                refAnimator.Update(0.1f);

                // Negative control: Animator with no Avatar stays frozen in T-pose / bind-pose.
                controlRig = BuildLiveHumanRig(out var controlBones, out var controlHandProp);
                var controlAnimator = controlRig.AddComponent<Animator>();
                controlAnimator.runtimeAnimatorController = controller;
                Assert.False(controlAnimator.isHuman);
                controlAnimator.Update(0.1f);
                Assert.True(Quaternion.Angle(bindRightUpperArmRot, controlBones["RightUpperArm"].localRotation) < 1e-3f,
                    "Control without humanoid Avatar must remain in bind-pose");
                Assert.True(Vector3.Distance(bindHandPropWorld, controlHandProp.position) < 1e-4f,
                    "Control hand prop must remain at T-pose world position");

                // Assert concrete post-evaluation bone rotations leave T-pose and match reference.
                Assert.True(Quaternion.Angle(bindRightUpperArmRot, liveBones["RightUpperArm"].localRotation) > 20f,
                    "RightUpperArm must leave T-pose after humanoid evaluation");
                Assert.True(Quaternion.Angle(bindLeftUpperArmRot, liveBones["LeftUpperArm"].localRotation) > 20f,
                    "LeftUpperArm must leave T-pose after humanoid evaluation");
                Assert.True(Quaternion.Angle(bindRightLowerArmRot, liveBones["RightLowerArm"].localRotation) > 20f,
                    "RightLowerArm must bend out of T-pose after humanoid evaluation");
                Assert.True(Quaternion.Angle(bindSpineRot, liveBones["Spine"].localRotation) > 5f,
                    "Spine must tilt out of T-pose after humanoid evaluation");
                Assert.True(Vector3.Distance(bindHandPropWorld, liveHandProp.position) > 0.15f,
                    "Hand-attached prop must move with animated arm bones");

                Assert.True(Quaternion.Angle(refBones["RightUpperArm"].localRotation, liveBones["RightUpperArm"].localRotation) < 0.1f);
                Assert.True(Quaternion.Angle(refBones["LeftUpperArm"].localRotation, liveBones["LeftUpperArm"].localRotation) < 0.1f);
                Assert.True(Quaternion.Angle(refBones["RightLowerArm"].localRotation, liveBones["RightLowerArm"].localRotation) < 0.1f);
                Assert.True(Quaternion.Angle(refBones["Spine"].localRotation, liveBones["Spine"].localRotation) < 0.1f);
                Assert.True(Vector3.Distance(refHandProp.position, liveHandProp.position) < 1e-3f);
            }
            finally
            {
                if (liveRig != null) Object.DestroyImmediate(liveRig);
                if (refRig != null) Object.DestroyImmediate(refRig);
                if (controlRig != null) Object.DestroyImmediate(controlRig);
                if (refAvatar != null) Object.DestroyImmediate(refAvatar);
                if (controller != null) Object.DestroyImmediate(controller);
                if (muscleClip != null) Object.DestroyImmediate(muscleClip);
                Native.DocumentLoaderOverride = prevDocOverride;
                Native.CallOverride = prevCallOverride;
                AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                AssetDatabaseRuntime.Clear();
            }
        }

        [Fact]
        public void HumanoidAvatarLoadedAfterSelectiveMeshUpgradesInPlaceAndAnimates()
        {
            const string modelGuid = "33333333333333333333333333333333";
            const long rootGoId = 919132149155446097;
            const long meshId = 4300000;
            const long avatarId = 9000000;

            var allDocs = BuildSyntheticHumanoidModelDocs(modelGuid, rootGoId, meshId, avatarId, 0, 0);
            int fullCalls = 0;
            int subdocCalls = 0;

            var prevInfoOverride = AssetDatabaseRuntime.InfoOverride;
            var prevDocOverride = Native.DocumentLoaderOverride;
            var prevCallOverride = Native.CallOverride;
            GameObject liveRig = null;
            AnimationClip muscleClip = null;
            AnimatorController controller = null;
            try
            {
                AssetDatabaseRuntime.Clear();
                AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, modelGuid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = modelGuid,
                        Path = "Assets/Models/CharacterMeshFirst.fbx",
                        Kind = "model",
                        MainFileId = rootGoId,
                    }
                    : null;
                Native.CallOverride = (method, _) => method == "model-messages" ? "{\"errors\":[],\"warnings\":[]}" : "{}";
                Native.DocumentLoaderOverride = key =>
                {
                    if (key.StartsWith("subdoc:", StringComparison.Ordinal))
                    {
                        subdocCalls++;
                        var rest = key.Substring("subdoc:".Length);
                        int colon = rest.IndexOf(':');
                        long fid = long.Parse(rest.Substring(0, colon));
                        var match = allDocs.FirstOrDefault(d => d.FileId == fid);
                        return match != null ? new List<YDocument> { match } : new List<YDocument>();
                    }
                    if (string.Equals(key, modelGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        fullCalls++;
                        return allDocs;
                    }
                    return null;
                };

                // 1. Mesh loads selectively without hydrating hierarchy.
                var mesh = AssetDatabaseRuntime.Load(modelGuid, meshId, typeof(Mesh)) as Mesh;
                Assert.NotNull(mesh);
                Assert.Equal(1, subdocCalls);
                Assert.Equal(0, fullCalls);
                int meshInstanceId = mesh.GetInstanceID();
                var loadedFile = AssetDatabaseRuntime.LoadedOrNull(modelGuid);
                Assert.True(loadedFile.HasDeferredModelHierarchy);

                // 2. Avatar requested next upgrades the partial model in place and preserves Mesh identity.
                var avatar = AssetDatabaseRuntime.Load(modelGuid, avatarId, typeof(Avatar)) as Avatar;
                Assert.NotNull(avatar);
                Assert.Equal(1, fullCalls);
                Assert.False(loadedFile.HasDeferredModelHierarchy);
                Assert.True(avatar.isHuman);
                var meshAfter = AssetDatabaseRuntime.Load(modelGuid, meshId, typeof(Mesh)) as Mesh;
                Assert.Same(mesh, meshAfter);
                Assert.Equal(meshInstanceId, meshAfter.GetInstanceID());

                // 3. Evaluating a humanoid clip with that Avatar animates bones out of T-pose.
                muscleClip = BuildHumanoidMusclePoseClip();
                controller = BuildSingleStateController(muscleClip);
                liveRig = BuildLiveHumanRig(out var liveBones, out _);
                var bindArmRot = liveBones["RightUpperArm"].localRotation;
                var animator = liveRig.AddComponent<Animator>();
                animator.avatar = avatar;
                animator.runtimeAnimatorController = controller;
                animator.Update(0.1f);
                Assert.True(Quaternion.Angle(bindArmRot, liveBones["RightUpperArm"].localRotation) > 20f);
            }
            finally
            {
                if (liveRig != null) Object.DestroyImmediate(liveRig);
                if (controller != null) Object.DestroyImmediate(controller);
                if (muscleClip != null) Object.DestroyImmediate(muscleClip);
                Native.DocumentLoaderOverride = prevDocOverride;
                Native.CallOverride = prevCallOverride;
                AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                AssetDatabaseRuntime.Clear();
            }
        }

        [Fact]
        public void HumanoidModelClipsLoadedFirstHydrateHierarchyAndAnimateBones()
        {
            const string modelGuidA = "44444444444444444444444444444444";
            const string modelGuidB = "55555555555555555555555555555555";
            const long rootGoId = 919132149155446097;
            const long meshId = 4300000;
            const long avatarId = 9000000;
            const long localHumanClipId = 7400000;
            const long inlineAvatarClipId = 7400001;

            var docsA = BuildSyntheticHumanoidModelDocs(modelGuidA, rootGoId, meshId, avatarId, localHumanClipId, 0);
            var docsB = BuildSyntheticHumanoidModelDocs(modelGuidB, rootGoId, meshId, 0, 0, inlineAvatarClipId);
            int fullCallsA = 0;
            int fullCallsB = 0;

            var prevInfoOverride = AssetDatabaseRuntime.InfoOverride;
            var prevDocOverride = Native.DocumentLoaderOverride;
            var prevCallOverride = Native.CallOverride;
            GameObject rigA = null;
            GameObject rigB = null;
            AnimatorController ctrlA = null;
            AnimatorController ctrlB = null;
            try
            {
                AssetDatabaseRuntime.Clear();
                AssetDatabaseRuntime.InfoOverride = g =>
                {
                    if (string.Equals(g, modelGuidA, StringComparison.OrdinalIgnoreCase))
                        return new AssetDatabaseRuntime.AssetInfo { Guid = modelGuidA, Path = "Assets/Models/HumanClipsA.fbx", Kind = "model", MainFileId = rootGoId };
                    if (string.Equals(g, modelGuidB, StringComparison.OrdinalIgnoreCase))
                        return new AssetDatabaseRuntime.AssetInfo { Guid = modelGuidB, Path = "Assets/Models/HumanClipsB.fbx", Kind = "model", MainFileId = rootGoId };
                    return null;
                };
                Native.CallOverride = (method, _) => method == "model-messages" ? "{\"errors\":[],\"warnings\":[]}" : "{}";
                Native.DocumentLoaderOverride = key =>
                {
                    if (key.StartsWith("subdoc:", StringComparison.Ordinal))
                    {
                        var rest = key.Substring("subdoc:".Length);
                        int colon = rest.IndexOf(':');
                        long fid = long.Parse(rest.Substring(0, colon));
                        string target = rest.Substring(colon + 1);
                        var src = string.Equals(target, modelGuidA, StringComparison.OrdinalIgnoreCase) ? docsA : docsB;
                        var match = src.FirstOrDefault(d => d.FileId == fid);
                        return match != null ? new List<YDocument> { match } : new List<YDocument>();
                    }
                    if (string.Equals(key, modelGuidA, StringComparison.OrdinalIgnoreCase))
                    {
                        fullCallsA++;
                        return docsA;
                    }
                    if (string.Equals(key, modelGuidB, StringComparison.OrdinalIgnoreCase))
                    {
                        fullCallsB++;
                        return docsB;
                    }
                    return null;
                };

                // Case A: humanoid clip with local m_UnboundHumanAvatar loaded FIRST.
                var clipA = AssetDatabaseRuntime.Load(modelGuidA, localHumanClipId, typeof(AnimationClip)) as AnimationClip;
                Assert.NotNull(clipA);
                Assert.Equal(1, fullCallsA);
                Assert.True(clipA.isHumanMotion, "Humanoid clip with local model avatar must convert to human motion");
                var avatarA = AssetDatabaseRuntime.Load(modelGuidA, avatarId, typeof(Avatar)) as Avatar;
                Assert.NotNull(avatarA);
                Assert.True(avatarA.isHuman);

                rigA = BuildLiveHumanRig(out var bonesA, out _);
                var bindArmA = bonesA["RightUpperArm"].localRotation;
                ctrlA = BuildSingleStateController(clipA);
                var animA = rigA.AddComponent<Animator>();
                animA.avatar = avatarA;
                animA.runtimeAnimatorController = ctrlA;
                animA.Update(0.1f);
                Assert.True(Quaternion.Angle(bindArmA, bonesA["RightUpperArm"].localRotation) > 20f,
                    "Model humanoid clip (local m_UnboundHumanAvatar) must animate RightUpperArm out of T-pose");

                // Case B: CopyFromOther humanoid clip with inline m_UnboundClipAvatar loaded FIRST.
                var clipB = AssetDatabaseRuntime.Load(modelGuidB, inlineAvatarClipId, typeof(AnimationClip)) as AnimationClip;
                Assert.NotNull(clipB);
                Assert.Equal(1, fullCallsB);
                Assert.True(clipB.isHumanMotion, "CopyFromOther humanoid clip with inline m_UnboundClipAvatar must convert to human motion");

                rigB = BuildLiveHumanRig(out var bonesB, out _);
                var bindArmB = bonesB["RightUpperArm"].localRotation;
                ctrlB = BuildSingleStateController(clipB);
                var animB = rigB.AddComponent<Animator>();
                animB.avatar = avatarA;
                animB.runtimeAnimatorController = ctrlB;
                animB.Update(0.1f);
                Assert.True(Quaternion.Angle(bindArmB, bonesB["RightUpperArm"].localRotation) > 20f,
                    "CopyFromOther humanoid clip (inline m_UnboundClipAvatar) must animate RightUpperArm out of T-pose");
            }
            finally
            {
                if (rigA != null) Object.DestroyImmediate(rigA);
                if (rigB != null) Object.DestroyImmediate(rigB);
                if (ctrlA != null) Object.DestroyImmediate(ctrlA);
                if (ctrlB != null) Object.DestroyImmediate(ctrlB);
                Native.DocumentLoaderOverride = prevDocOverride;
                Native.CallOverride = prevCallOverride;
                AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                AssetDatabaseRuntime.Clear();
            }
        }
    }
}
