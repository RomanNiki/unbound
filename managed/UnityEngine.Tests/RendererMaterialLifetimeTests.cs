using System.Collections.Generic;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Verifies the Unity Scripting API 6000.0 contract for <see cref="Renderer.material"/> and
    /// <see cref="Renderer.materials"/>: destroying the renderer that created an instanced material
    /// does not destroy that material, so another renderer referencing it via
    /// <see cref="Renderer.sharedMaterials"/> continues to draw it cleanly.
    /// </summary>
    public sealed class RendererMaterialLifetimeTests
    {
        static Mesh SingleTriangle()
        {
            var mesh = new Mesh();
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.SetTriangles(new[] { 0, 1, 2 }, 0);
            return mesh;
        }

        static List<FrameBuilder.DrawItem> CollectDraws(Renderer renderer)
        {
            var draws = new List<FrameBuilder.DrawItem>();
            renderer.CollectDraws(new FrameBuilder.CameraContext { Forward = Vector3.forward }, draws);
            return draws;
        }

        [Fact]
        public void InstancedMaterialSurvivesSourceRendererDestroy()
        {
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"Tests/RendererMaterialLifetime\" { SubShader { Pass { } } }");
            var baseMat = new Material(shader) { name = "BaseMat", color = Color.white };
            var mesh = SingleTriangle();
            var sourceGo = new GameObject("Source", typeof(MeshFilter), typeof(MeshRenderer));
            var survivorGo = new GameObject("Survivor", typeof(MeshFilter), typeof(MeshRenderer));
            Material inst = null;
            try
            {
                sourceGo.GetComponent<MeshFilter>().sharedMesh = mesh;
                survivorGo.GetComponent<MeshFilter>().sharedMesh = mesh;
                var source = sourceGo.GetComponent<MeshRenderer>();
                var survivor = survivorGo.GetComponent<MeshRenderer>();

                source.sharedMaterial = baseMat;
                inst = source.material;
                Assert.NotSame(baseMat, inst);
                Assert.Equal("BaseMat (Instance)", inst.name);
                inst.color = Color.green;

                survivor.sharedMaterials = source.sharedMaterials;
                Object.DestroyImmediate(sourceGo);
                sourceGo = null;

                Assert.True(inst != null);
                Assert.False(inst.m_Destroyed);
                Assert.Same(inst, survivor.sharedMaterial);
                Assert.Equal(Color.green, inst.color);
                var draws = CollectDraws(survivor);
                Assert.Same(inst, Assert.Single(draws).Material);

                // Control: explicitly destroying the instanced material causes fallback to Material.Error.
                Object.DestroyImmediate(inst);
                Assert.True(inst.m_Destroyed);
                Assert.Same(Material.Error, Assert.Single(CollectDraws(survivor)).Material);
                inst = null;
            }
            finally
            {
                if (sourceGo != null) Object.DestroyImmediate(sourceGo);
                if (survivorGo != null) Object.DestroyImmediate(survivorGo);
                if (inst != null) Object.DestroyImmediate(inst);
                Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(baseMat);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void InstancedMaterialsArraySurvivesSourceRendererDestroy()
        {
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"Tests/RendererMaterialsLifetime\" { SubShader { Pass { } } }");
            var baseA = new Material(shader) { name = "SlotA" };
            var baseB = new Material(shader) { name = "SlotB" };
            var sourceGo = new GameObject("Source", typeof(MeshRenderer));
            var survivorGo = new GameObject("Survivor", typeof(MeshRenderer));
            Material[] instances = null;
            try
            {
                var source = sourceGo.GetComponent<MeshRenderer>();
                var survivor = survivorGo.GetComponent<MeshRenderer>();
                source.sharedMaterials = new[] { baseA, baseB };
                instances = source.materials;
                Assert.Equal(2, instances.Length);
                Assert.NotSame(baseA, instances[0]);
                Assert.NotSame(baseB, instances[1]);

                survivor.sharedMaterials = source.sharedMaterials;
                Object.DestroyImmediate(sourceGo);
                sourceGo = null;

                Assert.False(instances[0].m_Destroyed);
                Assert.False(instances[1].m_Destroyed);
                Assert.Same(instances[0], survivor.sharedMaterials[0]);
                Assert.Same(instances[1], survivor.sharedMaterials[1]);
            }
            finally
            {
                if (sourceGo != null) Object.DestroyImmediate(sourceGo);
                if (survivorGo != null) Object.DestroyImmediate(survivorGo);
                if (instances != null)
                {
                    foreach (var m in instances)
                        if (m != null) Object.DestroyImmediate(m);
                }
                Object.DestroyImmediate(baseA);
                Object.DestroyImmediate(baseB);
                Object.DestroyImmediate(shader);
            }
        }
    }
}
