using System;
using System.Collections.Generic;
using UnityEngine;

namespace Unbound.Runtime.Humanoid
{
    /// <summary>Discovers humanoid bones and computes a canonical T-pose skeleton from a model's
    /// hierarchy when `ModelImporter.autoGenerateAvatarMappingIfUnspecified` is enabled and the
    /// imported `HumanDescription` leaves `human` or `skeleton` unspecified (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/humanmotionavatar).</summary>
    internal static class AvatarAutoMapping
    {
        const int HumanBoneCount = 55;
        const int HipsIndex = 0;
        const int LeftUpperLegIndex = 1;
        const int RightUpperLegIndex = 2;
        const int LeftLowerLegIndex = 3;
        const int RightLowerLegIndex = 4;
        const int LeftFootIndex = 5;
        const int RightFootIndex = 6;
        const int SpineIndex = 7;
        const int ChestIndex = 8;
        const int NeckIndex = 9;
        const int HeadIndex = 10;
        const int LeftShoulderIndex = 11;
        const int RightShoulderIndex = 12;
        const int LeftUpperArmIndex = 13;
        const int RightUpperArmIndex = 14;
        const int LeftLowerArmIndex = 15;
        const int RightLowerArmIndex = 16;
        const int LeftHandIndex = 17;
        const int RightHandIndex = 18;
        const int LeftToesIndex = 19;
        const int RightToesIndex = 20;
        const int LeftEyeIndex = 21;
        const int RightEyeIndex = 22;
        const int JawIndex = 23;
        const int LeftFingersFirst = 24;
        const int LeftFingersLast = 38;
        const int RightFingersFirst = 39;
        const int RightFingersLast = 53;
        const int UpperChestIndex = 54;

        /// <summary>A lightweight virtual transform node used to evaluate bind poses and T-pose
        /// adjustments without mutating the model prefab's live hierarchy.</summary>
        sealed class PoseNode
        {
            public readonly int Index;
            public readonly Transform Source;
            public readonly string Name;
            public PoseNode Parent;
            public readonly List<PoseNode> Children = new List<PoseNode>();

            public Vector3 LocalPosition;
            public Quaternion LocalRotation;
            public Vector3 LocalScale;

            public readonly Vector3 OrigLocalPosition;
            public readonly Quaternion OrigLocalRotation;
            public readonly Vector3 OrigLocalScale;

            public PoseNode(int index, Transform source, PoseNode parent)
            {
                Index = index;
                Source = source;
                Name = source.name;
                Parent = parent;
                LocalPosition = OrigLocalPosition = source.localPosition;
                LocalRotation = OrigLocalRotation = source.localRotation;
                LocalScale = OrigLocalScale = source.localScale;
            }

            public Matrix4x4 LocalToWorldMatrix
            {
                get
                {
                    var local = Matrix4x4.TRS(LocalPosition, LocalRotation, LocalScale);
                    return Parent == null ? local : Parent.LocalToWorldMatrix * local;
                }
            }

            public Vector3 WorldPosition =>
                Parent == null ? LocalPosition : Parent.LocalToWorldMatrix.MultiplyPoint3x4(LocalPosition);

            public Quaternion WorldRotation =>
                Parent == null ? LocalRotation : Parent.WorldRotation * LocalRotation;

            public Vector3 LossyScale
            {
                get
                {
                    if (Parent == null) return LocalScale;
                    var ps = Parent.LossyScale;
                    return new Vector3(ps.x * LocalScale.x, ps.y * LocalScale.y, ps.z * LocalScale.z);
                }
            }

            public void SetWorldPosition(Vector3 worldPos)
            {
                if (Parent == null)
                {
                    LocalPosition = worldPos;
                    return;
                }
                var inv = Parent.LocalToWorldMatrix.inverse;
                LocalPosition = inv.MultiplyPoint3x4(worldPos);
            }

            public void SetWorldRotation(Quaternion worldRot)
            {
                LocalRotation = Parent == null ? worldRot : Quaternion.Inverse(Parent.WorldRotation) * worldRot;
            }

            public void DetachKeepingWorld()
            {
                var wp = WorldPosition;
                var wr = WorldRotation;
                var ws = LossyScale;
                Parent = null;
                LocalPosition = wp;
                LocalRotation = wr;
                LocalScale = ws;
            }

            public void AttachKeepingWorld(PoseNode newParent)
            {
                var wp = WorldPosition;
                var wr = WorldRotation;
                var ws = LossyScale;
                Parent = newParent;
                if (newParent == null)
                {
                    LocalPosition = wp;
                    LocalRotation = wr;
                    LocalScale = ws;
                    return;
                }
                var inv = newParent.LocalToWorldMatrix.inverse;
                LocalPosition = inv.MultiplyPoint3x4(wp);
                LocalRotation = Quaternion.Inverse(newParent.WorldRotation) * wr;
                var ps = newParent.LossyScale;
                LocalScale = new Vector3(
                    Mathf.Abs(ps.x) > 1e-6f ? ws.x / ps.x : LocalScale.x,
                    Mathf.Abs(ps.y) > 1e-6f ? ws.y / ps.y : LocalScale.y,
                    Mathf.Abs(ps.z) > 1e-6f ? ws.z / ps.z : LocalScale.z);
            }

            public void RestoreOriginalPoseRecursive()
            {
                LocalPosition = OrigLocalPosition;
                LocalRotation = OrigLocalRotation;
                LocalScale = OrigLocalScale;
                for (int i = 0; i < Children.Count; i++)
                    Children[i].RestoreOriginalPoseRecursive();
            }
        }

        /// <summary>Populates unspecified `human` and/or `skeleton` arrays of
        /// <paramref name="description"/> from the hierarchy of <paramref name="modelRoot"/>,
        /// preserving any array that was already explicitly configured.</summary>
        public static void Populate(GameObject modelRoot, ref HumanDescription description)
        {
            if (modelRoot == null) return;
            bool needHuman = description.human == null || description.human.Length == 0;
            bool needSkeleton = description.skeleton == null || description.skeleton.Length == 0;
            if (!needHuman && !needSkeleton) return;

            var byTransform = new Dictionary<Transform, PoseNode>();
            var allNodes = new List<PoseNode>();
            var rootNode = BuildTree(modelRoot.transform, null, byTransform, allNodes);

            bool isBiped = BipedRig.IsBiped(rootNode);
            SampleBindPose(rootNode, byTransform);
            var boneNames = HumanTrait.BoneName;
            var humanNodes = new PoseNode[boneNames.Length];

            if (needHuman)
            {
                var modelBones = DiscoverModelBones(rootNode, byTransform);
                var mapped = isBiped ? BipedRig.MapBones(rootNode) : new BoneMapper(modelBones).Map(rootNode);
                var humanList = new List<HumanBone>(mapped.Count);
                for (int i = 0; i < boneNames.Length; i++)
                {
                    if (!mapped.TryGetValue(i, out var node) || node == null) continue;
                    humanNodes[i] = node;
                    humanList.Add(new HumanBone
                    {
                        boneName = node.Name,
                        humanName = boneNames[i],
                        limit = new HumanLimit { useDefaultValues = true },
                    });
                }
                description.human = humanList.ToArray();
            }
            else
            {
                var byName = new Dictionary<string, PoseNode>(allNodes.Count, StringComparer.Ordinal);
                for (int i = 0; i < allNodes.Count; i++)
                    byName.TryAdd(allNodes[i].Name, allNodes[i]);
                var humanIndexByName = new Dictionary<string, int>(boneNames.Length, StringComparer.Ordinal);
                for (int i = 0; i < boneNames.Length; i++)
                    humanIndexByName[boneNames[i]] = i;
                for (int i = 0; i < description.human.Length; i++)
                {
                    var hb = description.human[i];
                    if (hb.humanName != null && hb.boneName != null
                        && humanIndexByName.TryGetValue(hb.humanName, out int idx)
                        && byName.TryGetValue(hb.boneName, out var node))
                    {
                        humanNodes[idx] = node;
                    }
                }
            }

            if (needSkeleton)
            {
                if (!isBiped)
                {
                    float bindError = PoseAlignment.ComputePoseError(humanNodes);
                    rootNode.RestoreOriginalPoseRecursive();
                    float origError = PoseAlignment.ComputePoseError(humanNodes);
                    if (bindError < origError)
                        SampleBindPose(rootNode, byTransform);
                    PoseAlignment.EnforceTPose(humanNodes);
                }
                else
                {
                    BipedRig.ApplyTPose(rootNode, humanNodes);
                    description.m_HasTranslationDoF = true;
                }

                var skeletonList = new List<SkeletonBone>(allNodes.Count);
                CollectSkeletonBones(rootNode, isRoot: true, skeletonList);
                description.skeleton = skeletonList.ToArray();
            }
        }

        static PoseNode BuildTree(Transform t, PoseNode parent, Dictionary<Transform, PoseNode> map, List<PoseNode> all)
        {
            var node = new PoseNode(all.Count, t, parent);
            all.Add(node);
            map[t] = node;
            parent?.Children.Add(node);
            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
                BuildTree(children[i], node, map, all);
            return node;
        }

        static void CollectSkeletonBones(PoseNode node, bool isRoot, List<SkeletonBone> into)
        {
            into.Add(new SkeletonBone
            {
                name = node.Name,
                parentName = isRoot ? "" : node.Parent.Name,
                position = node.LocalPosition,
                rotation = node.LocalRotation,
                scale = node.LocalScale,
            });
            for (int i = 0; i < node.Children.Count; i++)
                CollectSkeletonBones(node.Children[i], isRoot: false, into);
        }

        // ------------------------------------------------------------------ bind pose & bone discovery

        static int DepthOf(Transform t)
        {
            int depth = 0;
            for (var p = t.parent; p != null; p = p.parent) depth++;
            return depth;
        }

        static void SampleBindPose(PoseNode rootNode, Dictionary<Transform, PoseNode> byTransform)
        {
            var skins = new List<SkinnedMeshRenderer>(rootNode.Source.GetComponentsInChildren<SkinnedMeshRenderer>());
            skins.Sort((a, b) => DepthOf(a.transform).CompareTo(DepthOf(b.transform)));
            foreach (var smr in skins)
            {
                var mesh = smr.sharedMesh;
                if (mesh == null || !byTransform.TryGetValue(smr.transform, out var skinNode)) continue;
                mesh.EnsureModelLoaded();
                var bindposes = mesh.bindposes;
                var bones = smr.m_Bones;
                if (bones == null || bones.Length == 0 || bindposes == null || bindposes.Length == 0) continue;

                var skinMatrix = skinNode.LocalToWorldMatrix;
                int count = Math.Min(bones.Length, bindposes.Length);
                var nodes = new PoseNode[count];
                var savedLocalPos = new Vector3[count];
                var savedParents = new Dictionary<PoseNode, PoseNode>(count);
                var detachOrder = new List<PoseNode>(count);

                for (int i = 0; i < count; i++)
                {
                    if (bones[i] == null || !byTransform.TryGetValue(bones[i], out var bn)) continue;
                    nodes[i] = bn;
                    savedLocalPos[i] = bn.LocalPosition;
                    if (!savedParents.ContainsKey(bn))
                    {
                        savedParents[bn] = bn.Parent;
                        detachOrder.Add(bn);
                    }
                }
                for (int i = 0; i < detachOrder.Count; i++)
                    detachOrder[i].DetachKeepingWorld();

                for (int i = 0; i < count; i++)
                {
                    var bn = nodes[i];
                    if (bn == null) continue;
                    if (!TryBindPoseBone(skinMatrix, bindposes[i], bn.LossyScale.z, out var pos, out var rot)) continue;
                    bn.LocalPosition = pos;
                    bn.LocalRotation = rot;
                }

                for (int i = 0; i < detachOrder.Count; i++)
                {
                    var bn = detachOrder[i];
                    bn.AttachKeepingWorld(savedParents[bn]);
                }
                for (int i = 0; i < count; i++)
                {
                    if (nodes[i] != null) nodes[i].LocalPosition = savedLocalPos[i];
                }
            }
        }

        static bool TryBindPoseBone(Matrix4x4 skinMatrix, Matrix4x4 bindpose, float boneLossyScaleZ, out Vector3 position, out Quaternion rotation)
        {
            var invBind = bindpose.inverse;
            var m = skinMatrix * invBind;
            var col0 = new Vector3(m.m00, m.m10, m.m20);
            var col1 = new Vector3(m.m01, m.m11, m.m21);
            var col2 = new Vector3(m.m02, m.m12, m.m22);
            var col3 = new Vector3(m.m03, m.m13, m.m23);
            float mag = col2.magnitude;
            if (!(mag > 1e-6f))
            {
                position = Vector3.zero;
                rotation = Quaternion.identity;
                return false;
            }
            float scaleZ = Mathf.Abs(boneLossyScaleZ);
            position = col3 * (scaleZ / mag);
            rotation = Vector3.Dot(Vector3.Cross(col0, col1), col2) >= 0f
                ? Quaternion.LookRotationSilent(col2, col1)
                : Quaternion.LookRotationSilent(-col2, -col1);
            return true;
        }

        static Dictionary<PoseNode, bool> DiscoverModelBones(PoseNode rootNode, Dictionary<Transform, PoseNode> byTransform)
        {
            var validBones = new Dictionary<PoseNode, bool>();
            var skinnedBones = new HashSet<PoseNode>();
            var skins = rootNode.Source.GetComponentsInChildren<SkinnedMeshRenderer>();
            foreach (var smr in skins)
            {
                var mesh = smr.sharedMesh;
                var bones = smr.m_Bones;
                if (mesh == null || bones == null || bones.Length == 0) continue;
                mesh.EnsureModelLoaded();
                var weights = mesh.boneWeights;
                var used = new bool[bones.Length];
                for (int i = 0; i < weights.Length; i++)
                {
                    var bw = weights[i];
                    if (bw.weight0 != 0f && bw.boneIndex0 >= 0 && bw.boneIndex0 < used.Length) used[bw.boneIndex0] = true;
                    if (bw.weight1 != 0f && bw.boneIndex1 >= 0 && bw.boneIndex1 < used.Length) used[bw.boneIndex1] = true;
                    if (bw.weight2 != 0f && bw.boneIndex2 >= 0 && bw.boneIndex2 < used.Length) used[bw.boneIndex2] = true;
                    if (bw.weight3 != 0f && bw.boneIndex3 >= 0 && bw.boneIndex3 < used.Length) used[bw.boneIndex3] = true;
                }
                for (int k = 0; k < bones.Length; k++)
                {
                    if (used[k] && bones[k] != null && byTransform.TryGetValue(bones[k], out var node))
                        skinnedBones.Add(node);
                }
            }

            ClassifyBoneSubtree(rootNode, validBones, skinnedBones, includeAll: false);
            if (validBones.Count < HumanTrait.RequiredBoneCount)
            {
                validBones.Clear();
                skinnedBones.Clear();
                ClassifyBoneSubtree(rootNode, validBones, skinnedBones, includeAll: true);
            }
            return validBones;
        }

        static bool ClassifyBoneSubtree(PoseNode node, Dictionary<PoseNode, bool> bones, HashSet<PoseNode> skinnedBones, bool includeAll)
        {
            bool isReal = includeAll;
            bool hasBoneChild = false;
            bool markParent = false;
            int childBoneCount = 0;
            for (int i = 0; i < node.Children.Count; i++)
            {
                if (ClassifyBoneSubtree(node.Children[i], bones, skinnedBones, includeAll))
                    childBoneCount++;
            }
            if (childBoneCount > 0) hasBoneChild = true;
            if (childBoneCount > 1) isReal = true;
            if (!isReal && skinnedBones.Contains(node)) isReal = true;
            if (!isReal)
            {
                var comps = node.Source.GetComponents<Component>();
                if (comps.Length > 1)
                {
                    var nodePos = node.WorldPosition;
                    for (int i = 0; i < comps.Length; i++)
                    {
                        if (comps[i] is not Renderer r || r is SkinnedMeshRenderer) continue;
                        var bounds = r.bounds;
                        bounds.extents = bounds.size;
                        if (node.Children.Count == 0 && node.Parent != null && bounds.Contains(node.Parent.WorldPosition))
                        {
                            if (node.Parent.Source.GetComponent<Renderer>() != null) isReal = true;
                            else markParent = true;
                        }
                        else if (bounds.Contains(nodePos))
                        {
                            isReal = true;
                        }
                    }
                }
            }

            if (isReal)
                bones[node] = true;
            else if (hasBoneChild)
            {
                if (!bones.ContainsKey(node)) bones[node] = false;
            }
            else if (markParent && node.Parent != null)
            {
                bones[node.Parent] = true;
            }
            return bones.ContainsKey(node);
        }

        // ------------------------------------------------------------------ biped rig detection & pose

        static class BipedRig
        {
            readonly struct BipedSlot
            {
                public readonly string Suffix;
                public readonly int HumanBone;
                public BipedSlot(string suffix, int humanBone) { Suffix = suffix; HumanBone = humanBone; }
            }

            static readonly BipedSlot[] Slots =
            {
                new BipedSlot("Pelvis", HipsIndex),
                new BipedSlot("L Thigh", LeftUpperLegIndex),
                new BipedSlot("R Thigh", RightUpperLegIndex),
                new BipedSlot("L Calf", LeftLowerLegIndex),
                new BipedSlot("R Calf", RightLowerLegIndex),
                new BipedSlot("L Foot", LeftFootIndex),
                new BipedSlot("R Foot", RightFootIndex),
                new BipedSlot("Spine", SpineIndex),
                new BipedSlot("Spine1", ChestIndex),
                new BipedSlot("Spine2", UpperChestIndex),
                new BipedSlot("Neck", NeckIndex),
                new BipedSlot("Head", HeadIndex),
                new BipedSlot("L Clavicle", LeftShoulderIndex),
                new BipedSlot("R Clavicle", RightShoulderIndex),
                new BipedSlot("L UpperArm", LeftUpperArmIndex),
                new BipedSlot("R UpperArm", RightUpperArmIndex),
                new BipedSlot("L Forearm", LeftLowerArmIndex),
                new BipedSlot("R Forearm", RightLowerArmIndex),
                new BipedSlot("L Hand", LeftHandIndex),
                new BipedSlot("R Hand", RightHandIndex),
                new BipedSlot("L Toe0", LeftToesIndex),
                new BipedSlot("R Toe0", RightToesIndex),
                new BipedSlot("L Finger0", 24), new BipedSlot("L Finger01", 25), new BipedSlot("L Finger02", 26),
                new BipedSlot("L Finger1", 27), new BipedSlot("L Finger11", 28), new BipedSlot("L Finger12", 29),
                new BipedSlot("L Finger2", 30), new BipedSlot("L Finger21", 31), new BipedSlot("L Finger22", 32),
                new BipedSlot("L Finger3", 33), new BipedSlot("L Finger31", 34), new BipedSlot("L Finger32", 35),
                new BipedSlot("L Finger4", 36), new BipedSlot("L Finger41", 37), new BipedSlot("L Finger42", 38),
                new BipedSlot("R Finger0", 39), new BipedSlot("R Finger01", 40), new BipedSlot("R Finger02", 41),
                new BipedSlot("R Finger1", 42), new BipedSlot("R Finger11", 43), new BipedSlot("R Finger12", 44),
                new BipedSlot("R Finger2", 45), new BipedSlot("R Finger21", 46), new BipedSlot("R Finger22", 47),
                new BipedSlot("R Finger3", 48), new BipedSlot("R Finger31", 49), new BipedSlot("R Finger32", 50),
                new BipedSlot("R Finger4", 51), new BipedSlot("R Finger41", 52), new BipedSlot("R Finger42", 53),
            };

            public static bool IsBiped(PoseNode root)
            {
                var mapped = new PoseNode[HumanBoneCount];
                return TryMatchAll(root, mapped);
            }

            public static Dictionary<int, PoseNode> MapBones(PoseNode root)
            {
                var result = new Dictionary<int, PoseNode>();
                var mapped = new PoseNode[HumanBoneCount];
                if (TryMatchAll(root, mapped))
                {
                    for (int i = 0; i < mapped.Length; i++)
                        if (mapped[i] != null) result[i] = mapped[i];
                }
                if (!result.ContainsKey(ChestIndex) && result.TryGetValue(UpperChestIndex, out var uc))
                {
                    result[ChestIndex] = uc;
                    result.Remove(UpperChestIndex);
                }
                return result;
            }

            static bool TryMatchAll(PoseNode root, PoseNode[] mapped)
            {
                for (int i = 0; i < Slots.Length; i++)
                {
                    int humanBone = Slots[i].HumanBone;
                    int parentBone = HumanTrait.GetParentBone(humanBone);
                    bool required = HumanTrait.RequiredBone(humanBone);
                    var searchRoot = parentBone != -1 ? mapped[parentBone] : root;
                    while (searchRoot == null && parentBone != -1 && !HumanTrait.RequiredBone(parentBone))
                    {
                        parentBone = HumanTrait.GetParentBone(parentBone);
                        searchRoot = parentBone != -1 ? mapped[parentBone] : null;
                    }
                    mapped[humanBone] = FindBySuffix(Slots[i].Suffix, searchRoot);
                    if (mapped[humanBone] == null && required) return false;
                }
                return true;
            }

            static PoseNode FindBySuffix(string suffix, PoseNode node)
            {
                if (node == null) return null;
                for (int i = 0; i < node.Children.Count; i++)
                {
                    if (node.Children[i].Name.EndsWith(suffix, StringComparison.Ordinal))
                        return node.Children[i];
                }
                for (int i = 0; i < node.Children.Count; i++)
                {
                    var found = FindBySuffix(suffix, node.Children[i]);
                    if (found != null) return found;
                }
                return null;
            }

            public static void ApplyTPose(PoseNode root, PoseNode[] humanNodes)
            {
                SetBipedRotations(root, ignore: true);
                var orientation = PoseAlignment.ComputeAvatarOrientation(humanNodes);
                root.SetWorldRotation(Quaternion.Inverse(orientation) * root.WorldRotation);
                PoseAlignment.MakeCharacterPositionValid(humanNodes);
            }

            static void SetBipedRotations(PoseNode node, bool ignore)
            {
                string n = node.Name;
                if (n.EndsWith("Pelvis", StringComparison.Ordinal))
                {
                    node.LocalRotation = Quaternion.Euler(270f, 90f, 0f);
                    ignore = false;
                }
                else if (n.EndsWith("Thigh", StringComparison.Ordinal)) node.LocalRotation = Quaternion.Euler(0f, 180f, 0f);
                else if (n.EndsWith("Toe0", StringComparison.Ordinal)) node.LocalRotation = Quaternion.Euler(0f, 0f, 270f);
                else if (n.EndsWith("L Clavicle", StringComparison.Ordinal)) node.LocalRotation = Quaternion.Euler(0f, 270f, 180f);
                else if (n.EndsWith("R Clavicle", StringComparison.Ordinal)) node.LocalRotation = Quaternion.Euler(0f, 90f, 180f);
                else if (n.EndsWith("L Hand", StringComparison.Ordinal)) node.LocalRotation = Quaternion.Euler(270f, 0f, 0f);
                else if (n.EndsWith("R Hand", StringComparison.Ordinal)) node.LocalRotation = Quaternion.Euler(90f, 0f, 0f);
                else if (n.EndsWith("L Finger0", StringComparison.Ordinal)) node.LocalRotation = Quaternion.Euler(0f, 315f, 0f);
                else if (n.EndsWith("R Finger0", StringComparison.Ordinal)) node.LocalRotation = Quaternion.Euler(0f, 45f, 0f);
                else if (!ignore) node.LocalRotation = Quaternion.identity;

                for (int i = 0; i < node.Children.Count; i++)
                    SetBipedRotations(node.Children[i], ignore);
            }
        }

        // ------------------------------------------------------------------ general humanoid auto-mapper

        enum Side { None, Left, Right }

        struct TemplateItem
        {
            public int Parent;
            public int Bone;
            public int MinStep;
            public int MaxStep;
            public float LengthRatio;
            public Vector3 Dir;
            public Side Side;
            public bool Optional;
            public bool AlwaysInclude;
            public string[] Keywords;
            public int[] ChildItems;
            public int TemplateIndex;

            public TemplateItem(int parent, int bone, int minStep, int maxStep, float lengthRatio, Vector3 dir, Side side,
                bool optional, bool alwaysInclude, params string[] keywords)
            {
                Parent = parent;
                Bone = bone;
                MinStep = minStep;
                MaxStep = maxStep;
                LengthRatio = lengthRatio;
                Dir = dir;
                Side = side;
                Optional = optional;
                AlwaysInclude = alwaysInclude;
                Keywords = keywords;
                ChildItems = null;
                TemplateIndex = 0;
            }
        }

        sealed class BoneMapper
        {
            static readonly string[] ShoulderKeywords = { "shoulder", "collar", "clavicle" };
            static readonly string[] UpperArmKeywords = { "up" };
            static readonly string[] LowerArmKeywords = { "lo", "fore", "elbow" };
            static readonly string[] HandKeywords = { "hand", "wrist" };
            static readonly string[] UpperLegKeywords = { "up", "thigh" };
            static readonly string[] LowerLegKeywords = { "lo", "calf", "knee", "shin" };
            static readonly string[] FootKeywords = { "foot", "ankle" };
            static readonly string[] ToeKeywords = { "toe", "!end", "!top", "!nub" };
            static readonly string[] NeckKeywords = { "neck" };
            static readonly string[] HeadKeywords = { "head" };
            static readonly string[] JawKeywords = { "jaw", "open", "!teeth", "!tongue", "!pony", "!braid", "!end", "!top", "!nub" };
            static readonly string[] EyeKeywords = { "eye", "ball", "!brow", "!lid", "!pony", "!braid", "!end", "!top", "!nub" };
            static readonly string[] ThumbKeywords = { "thu", "!palm", "!wrist", "!end", "!top", "!nub" };
            static readonly string[] IndexKeywords = { "ind", "point", "!palm", "!wrist", "!end", "!top", "!nub" };
            static readonly string[] MiddleKeywords = { "mid", "long", "!palm", "!wrist", "!end", "!top", "!nub" };
            static readonly string[] RingKeywords = { "rin", "!palm", "!wrist", "!end", "!top", "!nub" };
            static readonly string[] LittleKeywords = { "lit", "pin", "!palm", "!wrist", "!end", "!top", "!nub" };

            static readonly TemplateItem[] BodyTemplate = BuildBodyTemplate();
            static readonly TemplateItem[] LeftHandTemplate = BuildHandTemplate(LeftFingersFirst);
            static readonly TemplateItem[] RightHandTemplate = BuildHandTemplate(RightFingersFirst);

            static TemplateItem[] BuildBodyTemplate()
            {
                var items = new List<TemplateItem>
                {
                    new TemplateItem(-1, HipsIndex, 1, 3, 0f, Vector3.zero, Side.None, false, false),
                    new TemplateItem(HipsIndex, RightUpperLegIndex, 1, 2, 0f, Vector3.right, Side.Right, false, false, UpperLegKeywords),
                    new TemplateItem(RightUpperLegIndex, RightLowerLegIndex, 1, 2, 3f, -Vector3.up, Side.Right, false, false, LowerLegKeywords),
                    new TemplateItem(RightLowerLegIndex, RightFootIndex, 1, 2, 1f, -Vector3.up, Side.Right, false, false, FootKeywords),
                    new TemplateItem(RightFootIndex, RightToesIndex, 1, 2, 0.5f, Vector3.forward, Side.Right, true, true, ToeKeywords),
                    new TemplateItem(HipsIndex, SpineIndex, 1, 3, 0f, Vector3.up, Side.None, false, false),
                    new TemplateItem(SpineIndex, ChestIndex, 0, 3, 1.4f, Vector3.up, Side.None, true, false),
                    new TemplateItem(ChestIndex, UpperChestIndex, 0, 3, 1.4f, Vector3.up, Side.None, true, false),
                    new TemplateItem(UpperChestIndex, RightShoulderIndex, 1, 3, 0f, Vector3.right, Side.Right, true, false, ShoulderKeywords),
                    new TemplateItem(RightShoulderIndex, RightUpperArmIndex, 0, 2, 0.5f, Vector3.right, Side.Right, false, false, UpperArmKeywords),
                    new TemplateItem(RightUpperArmIndex, RightLowerArmIndex, 1, 2, 2f, Vector3.right, Side.Right, false, false, LowerArmKeywords),
                    new TemplateItem(RightLowerArmIndex, RightHandIndex, 1, 2, 1f, Vector3.right, Side.Right, false, false, HandKeywords),
                    new TemplateItem(UpperChestIndex, NeckIndex, 1, 3, 1.8f, Vector3.up, Side.None, true, false, NeckKeywords),
                    new TemplateItem(NeckIndex, HeadIndex, 0, 2, 0.3f, Vector3.up, Side.None, false, false, HeadKeywords),
                    new TemplateItem(HeadIndex, JawIndex, 1, 2, 0f, Vector3.forward, Side.None, true, false, JawKeywords),
                    new TemplateItem(HeadIndex, RightEyeIndex, 1, 2, 0f, new Vector3(1f, 1f, 1f), Side.Right, true, false, EyeKeywords),
                    new TemplateItem(RightHandIndex, -2, 1, 2, 0f, new Vector3(1f, -1f, 2f), Side.Right, true, false, ThumbKeywords),
                    new TemplateItem(RightHandIndex, -3, 1, 2, 0f, new Vector3(3f, 0f, 1f), Side.Right, true, false, IndexKeywords),
                };
                int baseCount = items.Count;
                for (int i = 0; i < baseCount; i++)
                {
                    var it = items[i];
                    if (it.Side != Side.Right) continue;
                    items.Add(new TemplateItem(
                        MirrorRightToLeftBone(it.Parent),
                        MirrorRightToLeftBone(it.Bone),
                        it.MinStep,
                        it.MaxStep,
                        it.LengthRatio,
                        new Vector3(-it.Dir.x, it.Dir.y, it.Dir.z),
                        Side.Left,
                        it.Optional,
                        it.AlwaysInclude,
                        it.Keywords));
                }
                var arr = items.ToArray();
                WireChildren(arr);
                return arr;
            }

            static int MirrorRightToLeftBone(int bone)
            {
                if (bone < 0) return bone;
                return bone switch
                {
                    RightUpperLegIndex => LeftUpperLegIndex,
                    RightLowerLegIndex => LeftLowerLegIndex,
                    RightFootIndex => LeftFootIndex,
                    RightToesIndex => LeftToesIndex,
                    RightShoulderIndex => LeftShoulderIndex,
                    RightUpperArmIndex => LeftUpperArmIndex,
                    RightLowerArmIndex => LeftLowerArmIndex,
                    RightHandIndex => LeftHandIndex,
                    RightEyeIndex => LeftEyeIndex,
                    _ => bone,
                };
            }

            static TemplateItem[] BuildHandTemplate(int firstFingerBone)
            {
                int b0 = firstFingerBone;
                var arr = new[]
                {
                    new TemplateItem(-2, -1, 1, 2, 0f, Vector3.zero, Side.None, false, false),
                    new TemplateItem(-1, b0 + 0, 1, 3, 0f, new Vector3(2f, 0f, 1f), Side.None, false, false, ThumbKeywords),
                    new TemplateItem(-1, b0 + 3, 1, 3, 0f, new Vector3(4f, 0f, 1f), Side.None, false, false, IndexKeywords),
                    new TemplateItem(-1, b0 + 6, 1, 3, 0f, new Vector3(4f, 0f, 0f), Side.None, false, false, MiddleKeywords),
                    new TemplateItem(-1, b0 + 9, 1, 3, 0f, new Vector3(4f, 0f, -1f), Side.None, false, false, RingKeywords),
                    new TemplateItem(-1, b0 + 12, 1, 3, 0f, new Vector3(4f, 0f, -2f), Side.None, false, false, LittleKeywords),
                    new TemplateItem(b0 + 0, b0 + 1, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 3, b0 + 4, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 6, b0 + 7, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 9, b0 + 10, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 12, b0 + 13, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 1, b0 + 2, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 4, b0 + 5, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 7, b0 + 8, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 10, b0 + 11, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                    new TemplateItem(b0 + 13, b0 + 14, 1, 1, 0f, Vector3.zero, Side.None, false, true),
                };
                WireChildren(arr);
                return arr;
            }

            static void WireChildren(TemplateItem[] items)
            {
                for (int i = 0; i < items.Length; i++)
                {
                    items[i].TemplateIndex = i;
                    var list = new List<int>();
                    for (int j = 0; j < items.Length; j++)
                        if (items[j].Parent == items[i].Bone) list.Add(j);
                    items[i].ChildItems = list.ToArray();
                }
            }

            sealed class MatchNode : IComparable<MatchNode>
            {
                public readonly MatchNode Parent;
                public List<MatchNode> Children = new List<MatchNode>();
                public bool DoMap;
                public readonly TemplateItem Item;
                public readonly PoseNode Bone;
                public float Score;
                public float SiblingScore;

                public MatchNode HumanBoneParent
                {
                    get
                    {
                        var cur = Parent;
                        while (cur.Parent != null && cur.Item.Bone < 0) cur = cur.Parent;
                        return cur;
                    }
                }

                public float TotalSiblingScore => Score + SiblingScore;

                public MatchNode(MatchNode parent, PoseNode bone, TemplateItem item)
                {
                    Parent = parent;
                    Bone = bone;
                    Item = item;
                }

                public int CompareTo(MatchNode other) =>
                    other?.TotalSiblingScore.CompareTo(TotalSiblingScore) ?? 1;
            }

            readonly Dictionary<PoseNode, bool> m_ValidBones;
            readonly Dictionary<(int, int, int, int), MatchNode> m_MatchCache = new Dictionary<(int, int, int, int), MatchNode>();
            readonly Dictionary<(int, string[]), int> m_GoodKeywordCache = new Dictionary<(int, string[]), int>();
            readonly Dictionary<(int, string[]), int> m_BadKeywordCache = new Dictionary<(int, string[]), int>();
            readonly Dictionary<int, string> m_LowerNiceNameCache = new Dictionary<int, string>();
            bool m_TreatDummyAsReal;
            Quaternion m_Orientation;
            int m_MappingOffset;
            TemplateItem[] m_Template;

            static bool HasAllRequiredBones(Dictionary<int, PoseNode> mapping)
            {
                for (int i = 0; i < HumanTrait.BoneCount; i++)
                {
                    if (HumanTrait.RequiredBone(i) && !mapping.ContainsKey(i))
                        return false;
                }
                return true;
            }

            public BoneMapper(Dictionary<PoseNode, bool> validBones)
            {
                m_ValidBones = validBones;
            }

            public Dictionary<int, PoseNode> Map(PoseNode root)
            {
                var mapping = new Dictionary<int, PoseNode>();
                m_Orientation = Quaternion.identity;
                m_Template = BodyTemplate;
                m_MappingOffset = 0;
                m_MatchCache.Clear();

                var rootMatch = new MatchNode(null, root, m_Template[0]);
                m_TreatDummyAsReal = false;
                MapFromRoot(rootMatch, mapping);
                if (!HasAllRequiredBones(mapping))
                {
                    mapping.Clear();
                    m_MatchCache.Clear();
                    m_TreatDummyAsReal = true;
                    MapFromRoot(rootMatch, mapping);
                }

                if (mapping.TryGetValue(LeftUpperLegIndex, out var lLeg)
                    && mapping.TryGetValue(RightUpperLegIndex, out var rLeg)
                    && mapping.TryGetValue(LeftUpperArmIndex, out var lArm)
                    && mapping.TryGetValue(RightUpperArmIndex, out var rArm))
                {
                    m_Orientation = PoseAlignment.ComputeAvatarOrientation(
                        lLeg.WorldPosition, rLeg.WorldPosition, lArm.WorldPosition, rArm.WorldPosition);
                    if (Vector3.Angle(m_Orientation * Vector3.up, Vector3.up) > 20f
                        || Vector3.Angle(m_Orientation * Vector3.forward, Vector3.forward) > 20f)
                    {
                        mapping.Clear();
                        m_MatchCache.Clear();
                        MapFromRoot(rootMatch, mapping);
                    }
                }

                if ((!m_ValidBones.TryGetValue(root, out bool rootIsReal) || !rootIsReal)
                    && mapping.TryGetValue(HipsIndex, out var hips))
                {
                    while (true)
                    {
                        var p = hips.Parent;
                        if (p != null && p != root && m_ValidBones.TryGetValue(p, out bool pReal) && pReal)
                        {
                            hips = p;
                            mapping[HipsIndex] = hips;
                            continue;
                        }
                        break;
                    }
                }

                if (!mapping.ContainsKey(ChestIndex) && mapping.TryGetValue(UpperChestIndex, out var uc))
                {
                    mapping[ChestIndex] = uc;
                    mapping.Remove(UpperChestIndex);
                }

                var bodyOrientation = m_Orientation;
                MapHand(mapping, bodyOrientation, LeftLowerArmIndex, LeftHandIndex, -Vector3.right,
                    LeftHandTemplate, LeftFingersFirst, LeftFingersLast);
                MapHand(mapping, bodyOrientation, RightLowerArmIndex, RightHandIndex, Vector3.right,
                    RightHandTemplate, RightFingersFirst, RightFingersLast);

                return mapping;
            }

            void MapHand(Dictionary<int, PoseNode> mapping, Quaternion bodyOrientation, int forearmIndex, int handIndex,
                Vector3 canonicalDir, TemplateItem[] handTemplate, int firstFinger, int lastFinger)
            {
                if (!mapping.TryGetValue(handIndex, out var hand) || !mapping.TryGetValue(forearmIndex, out var forearm))
                    return;
                m_Orientation = Quaternion.FromToRotation(bodyOrientation * canonicalDir, hand.WorldPosition - forearm.WorldPosition) * bodyOrientation;
                m_Template = handTemplate;
                m_MappingOffset = firstFinger;
                m_MatchCache.Clear();
                var handRoot = new MatchNode(null, forearm, m_Template[0]);
                m_TreatDummyAsReal = true;
                int before = mapping.Count;
                MapFromRoot(handRoot, mapping);
                if (mapping.Count < before + 3)
                {
                    for (int f = firstFinger; f <= lastFinger; f++) mapping.Remove(f);
                }
            }

            void MapFromRoot(MatchNode rootMatch, Dictionary<int, PoseNode> mapping)
            {
                var candidates = FindMatches(rootMatch, m_Template[0]);
                if (candidates != null && candidates.Count > 0)
                    ApplyMapping(candidates[0], mapping);
            }

            static void ApplyMapping(MatchNode match, Dictionary<int, PoseNode> mapping)
            {
                if (match.DoMap) mapping[match.Item.Bone] = match.Bone;
                for (int i = 0; i < match.Children.Count; i++)
                    ApplyMapping(match.Children[i], mapping);
            }

            string LowerNiceName(PoseNode bone)
            {
                if (m_LowerNiceNameCache.TryGetValue(bone.Index, out var cached)) return cached;
                string raw = bone.Name;
                int colon = raw.LastIndexOf(':');
                if (colon >= 0) raw = raw.Substring(colon + 1);
                string nice = Unbound.Runtime.EditorHooks.Current.NicifyVariableName(raw).ToLowerInvariant();
                m_LowerNiceNameCache[bone.Index] = nice;
                return nice;
            }

            int BadKeywordScore(PoseNode bone, string[] keywords)
            {
                if (keywords == null || keywords.Length == 0) return 0;
                var key = (bone.Index, keywords);
                if (m_BadKeywordCache.TryGetValue(key, out int cached)) return cached;

                int score = 0;
                var parent = bone.Parent;
                while (parent != null && parent.Parent != null && m_ValidBones.TryGetValue(parent, out bool isReal) && !isReal)
                    parent = parent.Parent;
                if (parent != null)
                {
                    string parentName = LowerNiceName(parent);
                    for (int i = 0; i < keywords.Length; i++)
                    {
                        var kw = keywords[i];
                        if (kw[0] != '!' && parentName.Contains(kw, StringComparison.Ordinal))
                        {
                            m_BadKeywordCache[key] = -20;
                            return -20;
                        }
                    }
                }
                string ownName = LowerNiceName(bone);
                for (int i = 0; i < keywords.Length; i++)
                {
                    var kw = keywords[i];
                    if (kw[0] == '!' && ownName.Contains(kw.AsSpan(1), StringComparison.Ordinal))
                    {
                        m_BadKeywordCache[key] = -1000;
                        return -1000;
                    }
                }
                m_BadKeywordCache[key] = score;
                return score;
            }

            int GoodKeywordScore(PoseNode bone, string[] keywords)
            {
                if (keywords == null || keywords.Length == 0) return 0;
                var key = (bone.Index, keywords);
                if (m_GoodKeywordCache.TryGetValue(key, out int cached)) return cached;

                int score = 0;
                string ownName = LowerNiceName(bone);
                for (int i = 0; i < keywords.Length; i++)
                {
                    var kw = keywords[i];
                    if (kw[0] != '!' && ownName.Contains(kw, StringComparison.Ordinal))
                    {
                        score = 20;
                        break;
                    }
                }
                m_GoodKeywordCache[key] = score;
                return score;
            }

            static bool IsSideSep(char c) => c == ' ' || c == '.' || c == ':' || c == '_' || c == '-';

            static bool MatchesSide(string boneName, bool left)
            {
                if (boneName.Contains(left ? "left" : "right", StringComparison.OrdinalIgnoreCase))
                    return true;
                char lo = left ? 'l' : 'r';
                char hi = left ? 'L' : 'R';
                for (int i = 0; i < boneName.Length; i++)
                {
                    char c = boneName[i];
                    if (c != lo && c != hi) continue;
                    bool leftOk = i == 0 || IsSideSep(boneName[i - 1]);
                    bool rightOk = i + 1 == boneName.Length || IsSideSep(boneName[i + 1]);
                    if (leftOk && rightOk) return true;
                }
                return false;
            }

            static int SidePoints(MatchNode match)
            {
                string name = match.Bone.Name;
                if (match.Item.Side == Side.None)
                    return MatchesSide(name, left: false) || MatchesSide(name, left: true) ? -1000 : 0;
                bool wantLeft = match.Item.Side == Side.Left;
                if (MatchesSide(name, wantLeft)) return 15;
                if (MatchesSide(name, !wantLeft)) return -1000;
                return 0;
            }

            static (int, int, int, int) MatchKey(MatchNode parentMatch, PoseNode bone, TemplateItem goal)
            {
                int p = parentMatch != null ? parentMatch.Bone.Index : -1;
                int gp = parentMatch?.Parent != null ? parentMatch.Parent.Bone.Index : -1;
                return (goal.TemplateIndex, bone.Index, p, gp);
            }

            List<MatchNode> FindMatches(MatchNode parentMatch, TemplateItem goal)
            {
                var results = new List<MatchNode>();
                var queue = new Queue<(PoseNode Bone, int Level)>();
                queue.Enqueue((parentMatch.Bone, 0));
                while (queue.Count > 0)
                {
                    var (bone, level) = queue.Dequeue();
                    if (level >= goal.MinStep
                        && (m_TreatDummyAsReal || m_ValidBones == null || (m_ValidBones.TryGetValue(bone, out bool real) && real)))
                    {
                        var key = MatchKey(parentMatch, bone, goal);
                        if (!m_MatchCache.TryGetValue(key, out var match))
                        {
                            match = new MatchNode(parentMatch, bone, goal);
                            EvaluateMatch(match);
                            m_MatchCache[key] = match;
                        }
                        if (match.Score > 0f) results.Add(match);
                    }
                    if (level >= goal.MaxStep) continue;
                    for (int i = 0; i < bone.Children.Count; i++)
                    {
                        var child = bone.Children[i];
                        if (m_ValidBones != null && !m_ValidBones.TryGetValue(child, out bool childReal)) continue;
                        bool passThrough = !m_TreatDummyAsReal && m_ValidBones != null && !m_ValidBones[child];
                        queue.Enqueue((child, passThrough ? level : level + 1));
                    }
                }
                if (results.Count == 0) return null;
                results.Sort();
                if (results[0].Score <= 0f) return null;
                if (results.Count > 3) results.RemoveRange(3, results.Count - 3);
                return results;
            }

            static bool IsAncestorOf(PoseNode commonParent, PoseNode candidateAncestor, PoseNode candidateDescendant)
            {
                var cur = candidateDescendant;
                while (cur != null && cur != commonParent)
                {
                    if (cur == candidateAncestor) return true;
                    cur = cur.Parent;
                }
                return false;
            }

            static bool SharePath(PoseNode commonParent, PoseNode a, PoseNode b) =>
                IsAncestorOf(commonParent, a, b) || IsAncestorOf(commonParent, b, a);

            static List<MatchNode> SelectBestChildren(MatchNode parentMatch, List<List<MatchNode>> lists)
            {
                var chosen = new List<MatchNode>();
                if (lists.Count == 1)
                {
                    chosen.Add(lists[0][0]);
                    return chosen;
                }
                var indices = ResolveChildConflicts(parentMatch, lists, new int[lists.Count], out _);
                for (int i = 0; i < indices.Length; i++)
                    if (indices[i] >= 0) chosen.Add(lists[i][indices[i]]);
                return chosen;
            }

            static int[] ResolveChildConflicts(MatchNode parentMatch, List<List<MatchNode>> lists, int[] choices, out float bestScore)
            {
                var conflicts = new List<int>();
                for (int i = 0; i < choices.Length; i++)
                {
                    if (choices[i] < 0) continue;
                    conflicts.Clear();
                    conflicts.Add(i);
                    for (int j = i + 1; j < choices.Length; j++)
                    {
                        if (choices[j] >= 0 && SharePath(parentMatch.Bone, lists[i][choices[i]].Bone, lists[j][choices[j]].Bone))
                            conflicts.Add(j);
                    }
                    if (conflicts.Count > 1) break;
                }
                if (conflicts.Count <= 1)
                {
                    bestScore = 0f;
                    for (int k = 0; k < choices.Length; k++)
                        if (choices[k] >= 0) bestScore += lists[k][choices[k]].TotalSiblingScore;
                    return choices;
                }
                float top = float.NegativeInfinity;
                int[] best = null;
                for (int keep = 0; keep < conflicts.Count; keep++)
                {
                    var alt = new int[choices.Length];
                    Array.Copy(choices, alt, choices.Length);
                    for (int other = 0; other < conflicts.Count; other++)
                    {
                        if (other == keep) continue;
                        int idx = conflicts[other];
                        alt[idx] = alt[idx] < lists[idx].Count - 1 ? alt[idx] + 1 : -1;
                    }
                    alt = ResolveChildConflicts(parentMatch, lists, alt, out float altScore);
                    if (best == null || altScore > top)
                    {
                        top = altScore;
                        best = alt;
                    }
                }
                bestScore = best != null ? top : 0f;
                return best ?? choices;
            }

            void EvaluateMatch(MatchNode match)
            {
                match.Score = 0f;
                match.SiblingScore = 0f;
                var childLists = new List<List<MatchNode>>();
                int expectedChildren = 0;
                var childItems = match.Item.ChildItems;
                if (childItems != null)
                {
                    for (int i = 0; i < childItems.Length; i++)
                    {
                        var goal = m_Template[childItems[i]];
                        if (goal.Parent != match.Item.Bone) continue;
                        expectedChildren++;
                        var found = FindMatches(match, goal);
                        if (found != null && found.Count > 0) childLists.Add(found);
                    }
                }

                bool reused = match.Bone == match.HumanBoneParent.Bone;
                if (childLists.Count > 0)
                {
                    match.Children = SelectBestChildren(match, childLists);
                    for (int i = 0; i < match.Children.Count; i++)
                    {
                        var child = match.Children[i];
                        match.Score += child.Score;
                        if (child.Bone == match.Bone && child.Item.Bone >= 0) reused = true;
                    }
                }

                if (!match.Item.Optional || !reused)
                    ScoreKeywords(match);

                if (match.Item.Dir != Vector3.zero)
                {
                    var dir = match.Item.Dir;
                    if (m_MappingOffset >= LeftFingersFirst && m_MappingOffset < RightFingersFirst)
                        dir.x = -dir.x;
                    var delta = (match.Bone.WorldPosition - match.HumanBoneParent.Bone.WorldPosition).normalized;
                    delta = Quaternion.Inverse(m_Orientation) * delta;
                    float alignment = Vector3.Dot(delta, dir) * (match.Item.Optional ? 5f : 10f);
                    match.SiblingScore += alignment;
                    if (alignment > 0f) match.Score += 10f;
                }

                if (m_MappingOffset == 0)
                {
                    int side = SidePoints(match);
                    if (match.Parent.Item.Side == Side.None || side < 0)
                        match.SiblingScore += side;
                }

                if (match.Score > 0f)
                {
                    if (match.Item.Optional && !reused) match.Score += 5f;
                    if (expectedChildren == 0 && match.Bone.Children.Count > 0) match.Score += 1f;
                    if (match.Item.LengthRatio != 0f && match.HumanBoneParent?.HumanBoneParent != null)
                    {
                        float len = Vector3.Distance(match.Bone.WorldPosition, match.HumanBoneParent.Bone.WorldPosition);
                        if (len == 0f && match.Bone != match.HumanBoneParent.Bone)
                            match.Score -= 1000f;
                        float parentLen = Vector3.Distance(match.HumanBoneParent.Bone.WorldPosition,
                            match.HumanBoneParent.HumanBoneParent.Bone.WorldPosition);
                        if (parentLen > 0f && len > 0f)
                        {
                            float logRatio = Mathf.Log(len / parentLen, 2f);
                            float logGoal = Mathf.Log(match.Item.LengthRatio, 2f);
                            match.Score += 10f * Mathf.Clamp(1f - 0.6f * Mathf.Abs(logRatio - logGoal), 0f, 1f);
                        }
                    }
                }

                if (match.Item.Bone >= 0 && (!match.Item.Optional || !reused))
                    match.DoMap = true;
            }

            void ScoreKeywords(MatchNode match)
            {
                int bad = BadKeywordScore(match.Bone, match.Item.Keywords);
                match.Score += bad;
                if (bad < 0) return;
                match.Score += GoodKeywordScore(match.Bone, match.Item.Keywords);
                if ((match.Item.Keywords == null || match.Item.Keywords.Length == 0) && match.Item.AlwaysInclude)
                    match.Score += 1f;
            }
        }

        // ------------------------------------------------------------------ T-pose alignment

        static class PoseAlignment
        {
            sealed class TargetPose
            {
                public readonly Vector3 Direction;
                public readonly bool GlobalSpace;
                public readonly float MaxAngle;
                public readonly Vector3 PlaneNormal;
                public readonly int[] ChildIndices;

                public TargetPose(Vector3 dir, bool globalSpace, float maxAngle, Vector3 planeNormal = default, int[] children = null)
                {
                    Direction = dir == Vector3.zero ? dir : dir.normalized;
                    GlobalSpace = globalSpace;
                    MaxAngle = maxAngle;
                    PlaneNormal = planeNormal;
                    ChildIndices = children;
                }
            }

            static readonly TargetPose[] Targets = BuildTargets();

            static TargetPose[] BuildTargets()
            {
                var t = new TargetPose[HumanBoneCount];
                t[HipsIndex] = new TargetPose(Vector3.up, true, 15f);
                t[LeftUpperLegIndex] = new TargetPose(new Vector3(-0.05f, -1f, 0f), true, 15f);
                t[RightUpperLegIndex] = new TargetPose(new Vector3(0.05f, -1f, 0f), true, 15f);
                t[LeftLowerLegIndex] = new TargetPose(new Vector3(-0.05f, -1f, -0.15f), true, 20f);
                t[RightLowerLegIndex] = new TargetPose(new Vector3(0.05f, -1f, -0.15f), true, 20f);
                t[LeftFootIndex] = new TargetPose(new Vector3(-0.05f, 0f, 1f), true, 20f, Vector3.up);
                t[RightFootIndex] = new TargetPose(new Vector3(0.05f, 0f, 1f), true, 20f, Vector3.up);
                t[SpineIndex] = new TargetPose(Vector3.up, true, 30f, default, new[] { ChestIndex, UpperChestIndex, NeckIndex, HeadIndex });
                t[ChestIndex] = new TargetPose(Vector3.up, true, 30f, default, new[] { UpperChestIndex, NeckIndex, HeadIndex });
                t[NeckIndex] = new TargetPose(Vector3.up, true, 30f);
                t[LeftShoulderIndex] = new TargetPose(-Vector3.right, true, 20f);
                t[RightShoulderIndex] = new TargetPose(Vector3.right, true, 20f);
                t[LeftUpperArmIndex] = new TargetPose(-Vector3.right, true, 5f);
                t[RightUpperArmIndex] = new TargetPose(Vector3.right, true, 5f);
                t[LeftLowerArmIndex] = new TargetPose(-Vector3.right, true, 5f);
                t[RightLowerArmIndex] = new TargetPose(Vector3.right, true, 5f);
                t[LeftHandIndex] = new TargetPose(-Vector3.right, false, 10f, Vector3.forward, new[] { 30 });
                t[RightHandIndex] = new TargetPose(Vector3.right, false, 10f, Vector3.forward, new[] { 45 });
                t[UpperChestIndex] = new TargetPose(Vector3.up, true, 30f, default, new[] { NeckIndex, HeadIndex });

                for (int hand = 0; hand < 2; hand++)
                {
                    int baseIdx = hand == 0 ? LeftFingersFirst : RightFingersFirst;
                    var thumbDir = hand == 0 ? new Vector3(-1f, 0f, 1f) : new Vector3(1f, 0f, 1f);
                    var fingerDir = hand == 0 ? -Vector3.right : Vector3.right;
                    for (int f = 0; f < 5; f++)
                    {
                        var dir = f == 0 ? thumbDir : fingerDir;
                        t[baseIdx + f * 3 + 0] = new TargetPose(dir, false, 10f);
                        t[baseIdx + f * 3 + 1] = new TargetPose(dir, false, 5f);
                        t[baseIdx + f * 3 + 2] = new TargetPose(dir, false, 5f);
                    }
                }
                return t;
            }

            public static Quaternion ComputeAvatarOrientation(PoseNode[] bones)
            {
                var lLeg = bones[LeftUpperLegIndex];
                var rLeg = bones[RightUpperLegIndex];
                var lArm = bones[LeftUpperArmIndex];
                var rArm = bones[RightUpperArmIndex];
                if (lLeg != null && rLeg != null && lArm != null && rArm != null)
                    return ComputeAvatarOrientation(lLeg.WorldPosition, rLeg.WorldPosition, lArm.WorldPosition, rArm.WorldPosition);
                return Quaternion.identity;
            }

            public static Quaternion ComputeAvatarOrientation(Vector3 leftUpLeg, Vector3 rightUpLeg, Vector3 leftArm, Vector3 rightArm)
            {
                var legSpan = Vector3.Normalize(rightUpLeg - leftUpLeg);
                var armSpan = Vector3.Normalize(rightArm - leftArm);
                var right = Vector3.Normalize(legSpan + armSpan);
                bool axisAligned = Mathf.Abs(right.x * right.y) < 0.05f
                    && Mathf.Abs(right.y * right.z) < 0.05f
                    && Mathf.Abs(right.z * right.x) < 0.05f;
                var hipsMid = (leftUpLeg + rightUpLeg) * 0.5f;
                var shouldersMid = (leftArm + rightArm) * 0.5f;
                var up = Vector3.Normalize(shouldersMid - hipsMid);
                if (axisAligned)
                {
                    int major = 0;
                    for (int i = 1; i < 3; i++)
                        if (Mathf.Abs(up[i]) > Mathf.Abs(up[major])) major = i;
                    float sign = Mathf.Sign(up[major]);
                    up = Vector3.zero;
                    up[major] = sign;
                }
                var forward = Vector3.Cross(right, up);
                if (forward == Vector3.zero || up == Vector3.zero) return Quaternion.identity;
                return Quaternion.LookRotationSilent(forward, up);
            }

            public static float ComputePoseError(PoseNode[] bones)
            {
                var orientation = ComputeAvatarOrientation(bones);
                float total = 0f;
                for (int i = 0; i < Targets.Length; i++)
                    total += BoneAlignmentError(bones, orientation, i);
                return total + CharacterPositionError(bones);
            }

            public static void EnforceTPose(PoseNode[] bones)
            {
                var orientation = ComputeAvatarOrientation(bones);
                for (int i = 0; i < Targets.Length; i++)
                {
                    AlignBone(bones, orientation, i);
                    if (i == HipsIndex) orientation = ComputeAvatarOrientation(bones);
                }
                MakeCharacterPositionValid(bones);
            }

            static float BoneAlignmentError(PoseNode[] bones, Quaternion orientation, int boneIndex)
            {
                var node = bones[boneIndex];
                var target = Targets[boneIndex];
                if (node == null || target == null) return 0f;
                if (boneIndex == HipsIndex)
                {
                    float rx = Vector3.Angle(orientation * Vector3.right, Vector3.right);
                    float ry = Vector3.Angle(orientation * Vector3.up, Vector3.up);
                    float rz = Vector3.Angle(orientation * Vector3.forward, Vector3.forward);
                    return Mathf.Max(0f, Mathf.Max(rx, Mathf.Max(ry, rz)) - target.MaxAngle);
                }
                var currentDir = BoneDirection(bones, boneIndex);
                if (currentDir == Vector3.zero) return 0f;
                var space = RotationSpace(bones, orientation, boneIndex);
                var goalDir = space * target.Direction;
                if (target.PlaneNormal != Vector3.zero)
                    currentDir = Vector3.ProjectOnPlane(currentDir, space * target.PlaneNormal);
                return Mathf.Max(0f, Vector3.Angle(currentDir, goalDir) - target.MaxAngle);
            }

            static void AlignBone(PoseNode[] bones, Quaternion orientation, int boneIndex)
            {
                var node = bones[boneIndex];
                var target = Targets[boneIndex];
                if (node == null || target == null) return;
                if (boneIndex == HipsIndex)
                {
                    float rx = Vector3.Angle(orientation * Vector3.right, Vector3.right);
                    float ry = Vector3.Angle(orientation * Vector3.up, Vector3.up);
                    float rz = Vector3.Angle(orientation * Vector3.forward, Vector3.forward);
                    if (rx > target.MaxAngle || ry > target.MaxAngle || rz > target.MaxAngle)
                        node.SetWorldRotation(Quaternion.Inverse(orientation) * node.WorldRotation);
                    return;
                }
                var currentDir = BoneDirection(bones, boneIndex);
                if (currentDir == Vector3.zero) return;
                var space = RotationSpace(bones, orientation, boneIndex);
                var goalDir = space * target.Direction;
                if (target.PlaneNormal != Vector3.zero)
                    currentDir = Vector3.ProjectOnPlane(currentDir, space * target.PlaneNormal);
                float angle = Vector3.Angle(currentDir, goalDir);
                if (angle > target.MaxAngle * 0.99f)
                {
                    var delta = Quaternion.FromToRotation(currentDir, goalDir);
                    PoseNode foot = null;
                    Quaternion savedFootRot = Quaternion.identity;
                    if (boneIndex == LeftUpperLegIndex || boneIndex == LeftLowerLegIndex) foot = bones[LeftFootIndex];
                    else if (boneIndex == RightUpperLegIndex || boneIndex == RightLowerLegIndex) foot = bones[RightFootIndex];
                    if (foot != null) savedFootRot = foot.WorldRotation;

                    float t = Mathf.Clamp01(1.05f - target.MaxAngle / angle);
                    delta = Quaternion.Slerp(Quaternion.identity, delta, t);
                    node.SetWorldRotation(delta * node.WorldRotation);
                    if (foot != null) foot.SetWorldRotation(savedFootRot);
                }
            }

            static Quaternion RotationSpace(PoseNode[] bones, Quaternion orientation, int boneIndex)
            {
                var adjust = Quaternion.identity;
                var target = Targets[boneIndex];
                if (!target.GlobalSpace)
                {
                    int parentBone = HumanTrait.GetParentBone(boneIndex);
                    if (parentBone > 0 && bones[parentBone] != null && Targets[parentBone] != null)
                    {
                        var parentDir = BoneDirection(bones, parentBone);
                        if (parentDir != Vector3.zero)
                            adjust = Quaternion.FromToRotation(orientation * Targets[parentBone].Direction, parentDir);
                    }
                }
                return adjust * orientation;
            }

            static int FirstHumanChild(int boneIndex)
            {
                for (int i = 0; i < HumanBoneCount; i++)
                    if (HumanTrait.GetParentBone(i) == boneIndex) return i;
                return -1;
            }

            static Vector3 BoneDirection(PoseNode[] bones, int boneIndex)
            {
                var target = Targets[boneIndex];
                if (target == null) return Vector3.zero;
                var node = bones[boneIndex];
                int childIdx = -1;
                if (target.ChildIndices != null)
                {
                    for (int i = 0; i < target.ChildIndices.Length; i++)
                    {
                        if (bones[target.ChildIndices[i]] != null) { childIdx = target.ChildIndices[i]; break; }
                    }
                }
                else
                {
                    childIdx = FirstHumanChild(boneIndex);
                }

                Vector3 delta;
                if (childIdx >= 0 && bones[childIdx] != null)
                    delta = bones[childIdx].WorldPosition - node.WorldPosition;
                else if (node.Children.Count == 1)
                    delta = node.Children[0].WorldPosition - node.WorldPosition;
                else
                    return Vector3.zero;
                return delta.normalized;
            }

            static float CharacterPositionError(PoseNode[] bones)
            {
                CharacterPositionAdjustment(bones, out float error);
                return error;
            }

            public static void MakeCharacterPositionValid(PoseNode[] bones)
            {
                var adjust = CharacterPositionAdjustment(bones, out _);
                if (adjust != Vector3.zero && bones[HipsIndex] != null)
                    bones[HipsIndex].SetWorldPosition(bones[HipsIndex].WorldPosition + adjust);
            }

            static Vector3 CharacterPositionAdjustment(PoseNode[] bones, out float error)
            {
                error = 0f;
                var lLeg = bones[LeftUpperLegIndex];
                var rLeg = bones[RightUpperLegIndex];
                if (lLeg == null || rLeg == null) return Vector3.zero;
                var hipsPos = (lLeg.WorldPosition + rLeg.WorldPosition) * 0.5f;

                bool hasToes = true;
                var lFoot = bones[LeftToesIndex];
                var rFoot = bones[RightToesIndex];
                if (lFoot == null || rFoot == null)
                {
                    hasToes = false;
                    lFoot = bones[LeftFootIndex];
                    rFoot = bones[RightFootIndex];
                }
                if (lFoot == null || rFoot == null) return Vector3.zero;

                var feetPos = (lFoot.WorldPosition + rFoot.WorldPosition) * 0.5f;
                float legHeight = hipsPos.y - feetPos.y;
                if (legHeight <= 0f) return Vector3.zero;

                var adjust = Vector3.zero;
                if (feetPos.y < 0f || feetPos.y > legHeight * (hasToes ? 0.1f : 0.3f))
                    adjust.y = -(hipsPos.y - legHeight * (hasToes ? 1.03f : 1.13f));
                if (Mathf.Abs(hipsPos.x) > 0.01f * legHeight)
                    adjust.x = -hipsPos.x;
                if (Mathf.Abs(hipsPos.z) > 0.2f * legHeight)
                    adjust.z = -hipsPos.z;
                error = adjust.magnitude * 100f / legHeight;
                return adjust;
            }
        }
    }
}
