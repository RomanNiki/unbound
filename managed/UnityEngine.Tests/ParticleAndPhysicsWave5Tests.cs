using System.Collections.Generic;
using Xunit;

namespace UnityEngine.Tests
{
    public class ParticleAndPhysicsWave5Tests
    {
        [Fact]
        public void ArticulationBody_UnmeasuredStructuralChangesApplyAfterStep()
        {
            using var _ = TestRelease.Pin(TestRelease.Unmeasured);
            var rootObj = new GameObject("ArticulationRoot");
            var childObj = new GameObject("ArticulationChild");
            try
            {
                var root = rootObj.AddComponent<ArticulationBody>();
                root.immovable = true;
                childObj.transform.SetParent(rootObj.transform, false);
                childObj.transform.localPosition = new Vector3(0f, -1f, 0f);
                var child = childObj.AddComponent<ArticulationBody>();
                child.jointType = ArticulationJointType.RevoluteJoint;
                child.twistLock = ArticulationDofLock.FreeMotion;

                // Simulate one step so the tree is stepped, then change structural properties.
                Physics.Simulate(1f / 60f);
                child.jointType = ArticulationJointType.PrismaticJoint;
                child.linearLockX = ArticulationDofLock.FreeMotion;
                child.twistLock = ArticulationDofLock.LockedMotion;

                Assert.Equal(ArticulationJointType.PrismaticJoint, child.jointType);
                Assert.Equal(ArticulationDofLock.FreeMotion, child.linearLockX);
                Assert.Equal(ArticulationDofLock.LockedMotion, child.twistLock);
            }
            finally
            {
                Object.DestroyImmediate(childObj);
                Object.DestroyImmediate(rootObj);
            }
        }

        [Fact]
        public void ForceField_GravityFocusPullsTowardFocusShellRatherThanOrigin()
        {
            static Vector3 SimulatePull(ParticleSystemForceFieldShape shape, float gravityFocus, Vector3 startPos)
            {
                var fieldObj = new GameObject("FocusField");
                var psObj = new GameObject("FocusPS");
                try
                {
                    var field = fieldObj.AddComponent<ParticleSystemForceField>();
                    field.shape = shape;
                    field.endRange = 4f;
                    field.length = 4f;
                    field.gravity = 1f;
                    field.gravityFocus = gravityFocus;

                    psObj.SetActive(false);
                    var ps = psObj.AddComponent<ParticleSystem>();
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    var main = ps.main;
                    main.playOnAwake = false;
                    main.startLifetime = 10f;
                    main.startSpeed = 0f;
                    main.simulationSpace = ParticleSystemSimulationSpace.World;
                    var emission = ps.emission;
                    emission.enabled = false;
                    var sh = ps.shape;
                    sh.enabled = false;
                    var ext = ps.externalForces;
                    ext.enabled = true;
                    psObj.SetActive(true);

                    ps.Emit(new ParticleSystem.EmitParams { position = startPos, velocity = Vector3.zero, startLifetime = 10f }, 1);
                    ps.Simulate(0.02f, false, false, false);
                    var particles = new ParticleSystem.Particle[1];
                    Assert.Equal(1, ps.GetParticles(particles));
                    return particles[0].velocity;
                }
                finally
                {
                    Object.DestroyImmediate(psObj);
                    Object.DestroyImmediate(fieldObj);
                }
            }

            // Control (gravityFocus = 0): particle at x=1 is pulled inward (-X) toward origin.
            var velOrigin = SimulatePull(ParticleSystemForceFieldShape.Sphere, 0f, new Vector3(1f, 0f, 0f));
            Assert.True(velOrigin.x < -0.1f, $"expected inward pull at focus=0, got {velOrigin}");

            // With gravityFocus = 0.75 (focus shell at r=3): particle at x=1 is pulled outward (+X) toward r=3.
            var velFocusSphere = SimulatePull(ParticleSystemForceFieldShape.Sphere, 0.75f, new Vector3(1f, 0f, 0f));
            Assert.True(velFocusSphere.x > 0.1f, $"expected outward pull toward focus shell on Sphere, got {velFocusSphere}");

            // Box shape with gravityFocus = 0.75 (focus face at x=3): particle at x=1 is pulled outward (+X).
            var velFocusBox = SimulatePull(ParticleSystemForceFieldShape.Box, 0.75f, new Vector3(1f, 0.2f, 0f));
            Assert.True(velFocusBox.x > 0.1f, $"expected outward pull toward focus face on Box, got {velFocusBox}");

            // Cylinder shape with gravityFocus = 0.75 (focus ring at r=3): particle at x=1 is pulled outward (+X).
            var velFocusCyl = SimulatePull(ParticleSystemForceFieldShape.Cylinder, 0.75f, new Vector3(1f, 0f, 0f));
            Assert.True(velFocusCyl.x > 0.1f, $"expected outward pull toward focus ring on Cylinder, got {velFocusCyl}");
        }

        [Fact]
        public void ForceField_VectorFieldSupportsSphereCurvesScaleAndRotationRandomness()
        {
            var fieldObj = new GameObject("GeneralField");
            var psObj = new GameObject("GeneralFieldPS");
            try
            {
                var tex = new Texture3D(2, 2, 2, TextureFormat.RGBAFloat, false);
                var cols = new Color[8];
                for (int i = 0; i < cols.Length; i++) cols[i] = new Color(0f, 1f, 0f, 1f);
                tex.SetPixels(cols);
                tex.Apply();

                fieldObj.transform.localScale = new Vector3(2f, 2f, 2f);
                var field = fieldObj.AddComponent<ParticleSystemForceField>();
                field.shape = ParticleSystemForceFieldShape.Sphere;
                field.endRange = 2f;
                field.gravity = 0f;
                field.vectorField = tex;
                field.vectorFieldSpeed = new ParticleSystem.MinMaxCurve(2f, AnimationCurve.Constant(0f, 1f, 1f));
                field.vectorFieldAttraction = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Constant(0f, 1f, 1f));
                field.rotationSpeed = new ParticleSystem.MinMaxCurve(1f, 3f);
                field.rotationAttraction = new ParticleSystem.MinMaxCurve(0.2f, 0.5f);
                field.rotationRandomness = new Vector2(0.5f, 0.5f);

                psObj.SetActive(false);
                var ps = psObj.AddComponent<ParticleSystem>();
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.useAutoRandomSeed = false;
                ps.randomSeed = 7;
                var main = ps.main;
                main.playOnAwake = false;
                main.startLifetime = 10f;
                main.startSpeed = 0f;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                var emission = ps.emission;
                emission.enabled = false;
                var sh = ps.shape;
                sh.enabled = false;
                var ext = ps.externalForces;
                ext.enabled = true;
                psObj.SetActive(true);

                ps.Emit(new ParticleSystem.EmitParams { position = new Vector3(1f, 0f, 0f), velocity = Vector3.zero, startLifetime = 10f }, 2);
                ps.Simulate(0.02f, false, false, false);
                ps.Simulate(0.02f, false, false, false);

                var particles = new ParticleSystem.Particle[2];
                Assert.Equal(2, ps.GetParticles(particles));
                // Vector field pushes in +Y; randomized rotation curves/randomness give distinct velocities to the two particles.
                Assert.True(particles[0].velocity.y > 0.1f, $"expected +Y from vector field, got {particles[0].velocity}");
                Assert.NotEqual(particles[0].velocity, particles[1].velocity);
            }
            finally
            {
                Object.DestroyImmediate(psObj);
                Object.DestroyImmediate(fieldObj);
            }
        }

        [Fact]
        public void ShapeModule_BoxThicknessControlsShellAndEdgeDepth()
        {
            static ParticleSystem.Particle[] EmitBox(ParticleSystemShapeType shapeType, Vector3 thickness)
            {
                var go = new GameObject("BoxThicknessPS");
                try
                {
                    go.SetActive(false);
                    var ps = go.AddComponent<ParticleSystem>();
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    ps.useAutoRandomSeed = false;
                    ps.randomSeed = 42;
                    var main = ps.main;
                    main.playOnAwake = false;
                    main.startSpeed = 0f;
                    main.startLifetime = 5f;
                    var emission = ps.emission;
                    emission.enabled = false;
                    var shape = ps.shape;
                    shape.enabled = true;
                    shape.shapeType = shapeType;
                    shape.scale = Vector3.one;
                    shape.boxThickness = thickness;
                    go.SetActive(true);

                    ps.Emit(64);
                    var arr = new ParticleSystem.Particle[64];
                    int n = ps.GetParticles(arr);
                    Assert.Equal(64, n);
                    return arr;
                }
                finally
                {
                    Object.DestroyImmediate(go);
                }
            }

            // Control: BoxShell with thickness (0,0,0) places every particle on an outer face (max(|x|,|y|,|z|) == 0.5).
            var thinShell = EmitBox(ParticleSystemShapeType.BoxShell, Vector3.zero);
            foreach (var p in thinShell)
            {
                float maxCoord = Mathf.Max(Mathf.Abs(p.position.x), Mathf.Max(Mathf.Abs(p.position.y), Mathf.Abs(p.position.z)));
                Assert.InRange(maxCoord, 0.499f, 0.501f);
            }

            // Thickened BoxShell (0.5, 0.5, 0.5): outer shell spans [0.25, 0.5] along the chosen face axis, with interior points < 0.49.
            var thickShell = EmitBox(ParticleSystemShapeType.BoxShell, new Vector3(0.5f, 0.5f, 0.5f));
            bool foundInterior = false;
            foreach (var p in thickShell)
            {
                float maxCoord = Mathf.Max(Mathf.Abs(p.position.x), Mathf.Max(Mathf.Abs(p.position.y), Mathf.Abs(p.position.z)));
                Assert.InRange(maxCoord, 0.249f, 0.501f);
                if (maxCoord < 0.48f) foundInterior = true;
            }
            Assert.True(foundInterior, "BoxShell with boxThickness=(0.5,0.5,0.5) should emit inside the thickened shell");

            // BoxEdge with thickness (0.5, 0.5, 0.5) emits inside the thickened edge bars.
            var thickEdge = EmitBox(ParticleSystemShapeType.BoxEdge, new Vector3(0.5f, 0.5f, 0.5f));
            bool foundEdgeInterior = false;
            foreach (var p in thickEdge)
            {
                float ax = Mathf.Abs(p.position.x), ay = Mathf.Abs(p.position.y), az = Mathf.Abs(p.position.z);
                int inBand = (ax >= 0.249f ? 1 : 0) + (ay >= 0.249f ? 1 : 0) + (az >= 0.249f ? 1 : 0);
                Assert.True(inBand >= 2, $"BoxEdge particle should lie in thickened edge bar, got {p.position}");
                if (ax < 0.48f && ay < 0.48f || ax < 0.48f && az < 0.48f || ay < 0.48f && az < 0.48f)
                    foundEdgeInterior = true;
            }
            Assert.True(foundEdgeInterior, "BoxEdge with boxThickness=(0.5,0.5,0.5) should thicken edge bars inward");
        }

        [Fact]
        public void TrailModule_SplitSubEmitterRibbonsAndAttachRibbonsToTransform()
        {
            var childObj = new GameObject("RibbonChild");
            try
            {
                childObj.transform.position = new Vector3(10f, 0f, 0f);
                childObj.SetActive(false);
                var child = childObj.AddComponent<ParticleSystem>();
                child.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                var main = child.main;
                main.playOnAwake = false;
                main.startLifetime = 10f;
                main.startSpeed = 0f;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                var emission = child.emission;
                emission.enabled = false;
                var trails = child.trails;
                trails.enabled = true;
                trails.mode = ParticleSystemTrailMode.Ribbon;
                trails.ribbonCount = 1;
                trails.worldSpace = true;
                childObj.SetActive(true);

                // Seed 4 particles belonging to two distinct sub-emitter parent seeds (2 each).
                var p = new ParticleSystem.Particle[4];
                for (int i = 0; i < 4; i++)
                {
                    p[i].position = new Vector3(i + 1f, 0f, 0f);
                    p[i].startLifetime = 10f;
                    p[i].remainingLifetime = 10f - (i + 1) * 0.5f;
                    p[i].startSize = 1f;
                    p[i].startColor = Color.white;
                    p[i].randomSeed = (uint)(100 + i);
                    p[i].m_ParentRandomSeed = i < 2 ? 111u : 222u;
                }
                child.SetParticles(p, 4);

                var rendered = new List<ParticleSystem.Trail>();

                // Control: splitSubEmitterRibbons = false, attachRibbonsToTransform = false -> 1 ribbon of 4 points.
                trails.splitSubEmitterRibbons = false;
                trails.attachRibbonsToTransform = false;
                child.RenderTrails(rendered);
                Assert.Single(rendered);
                Assert.Equal(4, rendered[0].Points.Count);

                // splitSubEmitterRibbons = true -> 2 separate ribbons of 2 points each (one per parent seed).
                trails.splitSubEmitterRibbons = true;
                child.RenderTrails(rendered);
                Assert.Equal(2, rendered.Count);
                Assert.Equal(2, rendered[0].Points.Count);
                Assert.Equal(2, rendered[1].Points.Count);

                // attachRibbonsToTransform = true -> prepends emitter transform.position (10, 0, 0) to each ribbon.
                trails.attachRibbonsToTransform = true;
                child.RenderTrails(rendered);
                Assert.Equal(2, rendered.Count);
                Assert.Equal(3, rendered[0].Points.Count);
                Assert.Equal(3, rendered[1].Points.Count);
                Assert.Equal(new Vector3(10f, 0f, 0f), rendered[0].Points[0]);
                Assert.Equal(new Vector3(10f, 0f, 0f), rendered[1].Points[0]);

                // Single particle with attachRibbonsToTransform = true and ribbonCount > m_Count still emits an attached ribbon.
                trails.splitSubEmitterRibbons = false;
                trails.ribbonCount = 2;
                child.SetParticles(p, 1);
                child.RenderTrails(rendered);
                Assert.Single(rendered);
                Assert.Equal(2, rendered[0].Points.Count);
                Assert.Equal(new Vector3(10f, 0f, 0f), rendered[0].Points[0]);
            }
            finally
            {
                Object.DestroyImmediate(childObj);
            }
        }
    }
}
