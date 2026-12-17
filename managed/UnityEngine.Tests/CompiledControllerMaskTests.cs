using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unbound.Runtime;
using UnityEditor.Animations;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class CompiledControllerMaskTests : IDisposable
    {
        readonly List<Object> m_Created = new List<Object>();

        public void Dispose()
        {
            for (int i = m_Created.Count - 1; i >= 0; i--)
                if (m_Created[i] != null) Object.DestroyImmediate(m_Created[i]);
            m_Created.Clear();
        }

        T Track<T>(T obj) where T : Object
        {
            m_Created.Add(obj);
            return obj;
        }

        AnimationClip MakeClip(string name, params (string Path, float X)[] targets)
        {
            var clip = Track(new AnimationClip { name = name });
            foreach (var (path, x) in targets)
            {
                var curve = new AnimationCurve(new Keyframe(0f, x), new Keyframe(1f, x));
                clip.SetCurve(path, typeof(Transform), "localPosition.x", curve);
            }
            return clip;
        }

        static string BuildCompiledYaml(
            bool includeUpperPathsInTos,
            (uint PathHash, float Weight)[] upperSkeletonMask,
            (uint Word0, uint Word1, uint Word2)? upperBodyMask)
        {
            uint baseLayerHash = HashedBindings.Crc32("Base Layer");
            uint upperLayerHash = HashedBindings.Crc32("Upper Layer");
            uint baseStateHash = HashedBindings.Crc32("Base Layer.BaseState");
            uint upperStateHash = HashedBindings.Crc32("Upper Layer.UpperState");

            var sb = new StringBuilder();
            sb.AppendLine("m_Name: CompiledRig");
            sb.AppendLine("m_AnimationClips:");
            sb.AppendLine("- {fileID: 100}");
            sb.AppendLine("- {fileID: 200}");
            sb.AppendLine("m_TOS:");
            void Tos(uint h, string s)
            {
                sb.AppendLine("- first: " + h);
                sb.AppendLine("  second: " + s);
            }
            Tos(baseLayerHash, "Base Layer");
            Tos(upperLayerHash, "Upper Layer");
            Tos(baseStateHash, "Base Layer.BaseState");
            Tos(upperStateHash, "Upper Layer.UpperState");
            if (includeUpperPathsInTos)
            {
                Tos(HashedBindings.Crc32("Lower"), "Lower");
                Tos(HashedBindings.Crc32("Upper"), "Upper");
            }
            sb.AppendLine("m_Controller:");
            sb.AppendLine("  m_LayerArray:");
            // Base layer
            sb.AppendLine("  - data:");
            sb.AppendLine("      m_StateMachineIndex: 0");
            sb.AppendLine("      m_StateMachineSynchronizedLayerIndex: 0");
            sb.AppendLine("      m_Binding: " + baseLayerHash);
            sb.AppendLine("      (int&)m_LayerBlendingMode: 0");
            sb.AppendLine("      m_DefaultWeight: 1");
            sb.AppendLine("      m_SyncedLayerAffectsTiming: 0");
            sb.AppendLine("      m_IKPass: 0");
            sb.AppendLine("      m_BodyMask:");
            sb.AppendLine("        word0: 4294967295");
            sb.AppendLine("        word1: 4294967295");
            sb.AppendLine("        word2: 524287");
            sb.AppendLine("      m_SkeletonMask:");
            sb.AppendLine("        data:");
            sb.AppendLine("          m_Data: []");
            // Upper layer
            sb.AppendLine("  - data:");
            sb.AppendLine("      m_StateMachineIndex: 1");
            sb.AppendLine("      m_StateMachineSynchronizedLayerIndex: 0");
            sb.AppendLine("      m_Binding: " + upperLayerHash);
            sb.AppendLine("      (int&)m_LayerBlendingMode: 0");
            sb.AppendLine("      m_DefaultWeight: 1");
            sb.AppendLine("      m_SyncedLayerAffectsTiming: 0");
            sb.AppendLine("      m_IKPass: 0");
            if (upperBodyMask.HasValue)
            {
                var (w0, w1, w2) = upperBodyMask.Value;
                sb.AppendLine("      m_BodyMask:");
                sb.AppendLine("        word0: " + w0);
                sb.AppendLine("        word1: " + w1);
                sb.AppendLine("        word2: " + w2);
            }
            sb.AppendLine("      m_SkeletonMask:");
            sb.AppendLine("        data:");
            if (upperSkeletonMask != null && upperSkeletonMask.Length > 0)
            {
                sb.AppendLine("          m_Data:");
                foreach (var (h, w) in upperSkeletonMask)
                {
                    sb.AppendLine("          - m_PathHash: " + h);
                    sb.AppendLine("            m_Weight: " + w.ToString(CultureInfo.InvariantCulture));
                }
            }
            else
            {
                sb.AppendLine("          m_Data: []");
            }
            sb.AppendLine("  m_StateMachineArray:");
            void Machine(uint stateHash, int clipIndex)
            {
                sb.AppendLine("  - data:");
                sb.AppendLine("      m_DefaultState: 0");
                sb.AppendLine("      m_StateConstantArray:");
                sb.AppendLine("      - data:");
                sb.AppendLine("          m_FullPathID: " + stateHash);
                sb.AppendLine("          m_PathID: " + stateHash);
                sb.AppendLine("          m_NameID: " + stateHash);
                sb.AppendLine("          m_Speed: 1");
                sb.AppendLine("          m_CycleOffset: 0");
                sb.AppendLine("          m_IKOnFeet: 0");
                sb.AppendLine("          m_WriteDefaultValues: 1");
                sb.AppendLine("          m_Loop: 1");
                sb.AppendLine("          m_Mirror: 0");
                sb.AppendLine("          m_BlendTreeConstantIndexArray:");
                sb.AppendLine("          - 0");
                sb.AppendLine("          m_BlendTreeConstantArray:");
                sb.AppendLine("          - data:");
                sb.AppendLine("              m_NodeArray:");
                sb.AppendLine("              - data:");
                sb.AppendLine("                  m_BlendType: 0");
                sb.AppendLine("                  m_ClipID: " + clipIndex);
                sb.AppendLine("                  m_Duration: 1");
                sb.AppendLine("                  m_CycleOffset: 0");
                sb.AppendLine("                  m_Mirror: 0");
            }
            Machine(baseStateHash, 0);
            Machine(upperStateHash, 1);
            sb.AppendLine("  m_Values:");
            sb.AppendLine("    data: {}");
            sb.AppendLine("  m_DefaultValues:");
            sb.AppendLine("    data: {}");
            return sb.ToString();
        }

        sealed class ClipResolver : IReferenceResolver
        {
            readonly Dictionary<long, Object> m_Objects;
            public ClipResolver(Dictionary<long, Object> objects) => m_Objects = objects;
            public Object Resolve(ObjectRef reference, Type expectedType) =>
                m_Objects.TryGetValue(reference.FileId, out var obj) ? obj : null;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void CompiledSkeletonMaskRestrictsUpperLayerWithoutOverwritingLowerBone(bool includePathsInTos)
        {
            var baseClip = MakeClip("Base", ("Lower", 10f), ("Upper", 20f));
            var upperClip = MakeClip("Upper", ("Lower", 99f), ("Upper", 77f));
            var resolver = new ClipResolver(new Dictionary<long, Object> { [100] = baseClip, [200] = upperClip });

            // Masked controller: Upper is active (weight 1), Lower is inactive (weight 0).
            var maskedController = Track(new AnimatorController());
            var maskedYaml = BuildCompiledYaml(
                includePathsInTos,
                new[] { (HashedBindings.Crc32("Lower"), 0f), (HashedBindings.Crc32("Upper"), 1f) },
                upperBodyMask: null);
            CompiledController.Read(maskedController, TestYaml.Parse(maskedYaml), resolver);

            Assert.Null(maskedController.m_Layers[0].Mask);
            Assert.NotNull(maskedController.m_Layers[1].Mask);
            Assert.False(maskedController.m_Layers[1].Mask.Allows("Lower"));
            Assert.True(maskedController.m_Layers[1].Mask.Allows("Upper"));

            // Control: unmasked controller overrides both bones.
            var unmaskedController = Track(new AnimatorController());
            var unmaskedYaml = BuildCompiledYaml(includePathsInTos, null, (0xFFFFFFFFu, 0xFFFFFFFFu, 0x7FFFFu));
            CompiledController.Read(unmaskedController, TestYaml.Parse(unmaskedYaml), resolver);
            Assert.Null(unmaskedController.m_Layers[1].Mask);

            (float LowerX, float UpperX) Run(RuntimeAnimatorController controller)
            {
                var root = Track(new GameObject("Rig"));
                var lower = Track(new GameObject("Lower"));
                var upper = Track(new GameObject("Upper"));
                lower.transform.SetParent(root.transform, false);
                upper.transform.SetParent(root.transform, false);
                var animator = root.AddComponent<Animator>();
                animator.runtimeAnimatorController = controller;
                animator.Update(0.1f);
                return (lower.transform.localPosition.x, upper.transform.localPosition.x);
            }

            var maskedPose = Run(maskedController);
            var controlPose = Run(unmaskedController);

            // Control proves the upper layer overrides Lower when unmasked.
            Assert.Equal(99f, controlPose.LowerX, 3);
            Assert.Equal(77f, controlPose.UpperX, 3);
            // Masked compiled controller preserves Lower from base layer and applies Upper from upper layer.
            Assert.Equal(10f, maskedPose.LowerX, 3);
            Assert.Equal(77f, maskedPose.UpperX, 3);
        }

        [Fact]
        public void CompiledBodyMaskDecodesHumanoidBodyParts()
        {
            var clip = MakeClip("Clip", ("Upper", 1f));
            var resolver = new ClipResolver(new Dictionary<long, Object> { [100] = clip, [200] = clip });

            // Enable Head (word0 bits 10..21), LeftArm (word1 bits 6..14), RightArm (word1 bits 15..23), LeftHandIK (word1 bit 26).
            uint w0 = 0x003FFC00u;
            uint w1 = 0x00007FC0u | 0x00FF8000u | 0x04000000u;
            var controller = Track(new AnimatorController());
            CompiledController.Read(controller, TestYaml.Parse(BuildCompiledYaml(false, null, (w0, w1, 0u))), resolver);

            var mask = controller.m_Layers[1].Mask;
            Assert.NotNull(mask);
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.Root));
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.Body));
            Assert.True(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.Head));
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.LeftLeg));
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.RightLeg));
            Assert.True(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.LeftArm));
            Assert.True(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.RightArm));
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.LeftFingers));
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.RightFingers));
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.LeftFootIK));
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.RightFootIK));
            Assert.True(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.LeftHandIK));
            Assert.False(mask.GetHumanoidBodyPartActive(AvatarMaskBodyPart.RightHandIK));
        }
    }
}
