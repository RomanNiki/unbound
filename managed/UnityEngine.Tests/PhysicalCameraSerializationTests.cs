using System;
using System.Collections.Generic;
using System.Text;
using Unbound.Runtime;
using Unbound.Tests;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class PhysicalCameraSerializationTests
    {
        sealed class NullResolver : IReferenceResolver
        {
            public Object Resolve(ObjectRef reference, Type expected) => null;
        }

        static YNode SerializeCamera(Camera camera)
        {
            var sb = new StringBuilder("--- !u!20 &1\nCamera:\n");
            camera.WriteSerialized(new UnityYamlWriter.Writer(
                sb,
                new Dictionary<Object, long>(ReferenceEqualityComparer.Instance),
                null,
                null,
                new AssetDatabaseRuntime.Locations()));
            return UnityYaml.Parse(sb.ToString())[0].Body;
        }

        static YNode PhysicalCameraBody(int projectionMode = 2) =>
            YNode.MakeMap(
                ("m_projectionMatrixMode", YNode.MakeScalar(projectionMode.ToString())),
                ("m_GateFitMode", YNode.MakeScalar(((int)Camera.GateFitMode.Horizontal).ToString())),
                ("m_FocalLength", YNode.MakeScalar("221.57365")),
                ("m_SensorSize", YNode.MakeMap(("x", YNode.MakeScalar("36.5")), ("y", YNode.MakeScalar("24")))),
                ("m_LensShift", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("-0.59")))),
                ("near clip plane", YNode.MakeScalar("0.3")),
                ("far clip plane", YNode.MakeScalar("1000")),
                ("field of view", YNode.MakeScalar("6.2")));

        [Fact]
        public void ReadSerialized_CloneAndCopyFrom_PreservePhysicalCameraAndProjectionMode()
        {
            var srcGo = new GameObject("PhysCamSrc");
            var copyGo = new GameObject("PhysCamCopy");
            var explicitGo = new GameObject("ExplicitCam");
            var explicitCopyGo = new GameObject("ExplicitCamCopy");
            GameObject clone1 = null;
            GameObject clone2 = null;
            GameObject explicitClone = null;
            try
            {
                var src = srcGo.AddComponent<Camera>();
                src.ReadSerialized(PhysicalCameraBody(projectionMode: 2), new NullResolver());

                Assert.True(src.usePhysicalProperties);
                Assert.Equal(Camera.GateFitMode.Horizontal, src.gateFit);
                Assert.Equal(221.57365f, src.focalLength, 4);
                Assert.Equal(new Vector2(36.5f, 24f), src.sensorSize);
                Assert.Equal(new Vector2(0f, -0.59f), src.lensShift);
                Assert.Equal(Camera.FocalLengthToFieldOfView(221.57365f, 24f), src.fieldOfView, 4);

                // Single clone, chained clone, and CopyFrom must preserve physical properties and serialized mode.
                clone1 = Object.Instantiate(srcGo);
                clone2 = Object.Instantiate(clone1);
                var copied = copyGo.AddComponent<Camera>();
                copied.CopyFrom(src);

                foreach (var cam in new[] { clone1.GetComponent<Camera>(), clone2.GetComponent<Camera>(), copied })
                {
                    Assert.True(cam.usePhysicalProperties);
                    Assert.Equal(Camera.GateFitMode.Horizontal, cam.gateFit);
                    Assert.Equal(221.57365f, cam.focalLength, 4);
                    Assert.Equal(new Vector2(36.5f, 24f), cam.sensorSize);
                    Assert.Equal(new Vector2(0f, -0.59f), cam.lensShift);

                    var written = SerializeCamera(cam);
                    Assert.Equal(2, written.Int("m_projectionMatrixMode", -1));
                    Assert.Equal((int)Camera.GateFitMode.Horizontal, written.Int("m_GateFitMode", -1));
                    Assert.Equal(221.57365f, written.Float("m_FocalLength"), 3);
                    Assert.Equal(new Vector2(36.5f, 24f), written.Vector2("m_SensorSize"));
                    Assert.Equal(new Vector2(0f, -0.59f), written.Vector2("m_LensShift"));
                }

                // Control: explicit non-physical projection mode (0) must survive clone and CopyFrom.
                var explicitCam = explicitGo.AddComponent<Camera>();
                explicitCam.ReadSerialized(PhysicalCameraBody(projectionMode: 0), new NullResolver());
                Assert.False(explicitCam.usePhysicalProperties);
                Assert.Equal(0, SerializeCamera(explicitCam).Int("m_projectionMatrixMode", -1));

                explicitClone = Object.Instantiate(explicitGo);
                var explicitCopied = explicitCopyGo.AddComponent<Camera>();
                explicitCopied.CopyFrom(explicitCam);
                Assert.Equal(0, SerializeCamera(explicitClone.GetComponent<Camera>()).Int("m_projectionMatrixMode", -1));
                Assert.Equal(0, SerializeCamera(explicitCopied).Int("m_projectionMatrixMode", -1));

                // Turning physical properties off on a mode-2 camera writes mode 1 (implicit).
                copied.usePhysicalProperties = false;
                Assert.Equal(1, SerializeCamera(copied).Int("m_projectionMatrixMode", -1));
            }
            finally
            {
                if (explicitClone != null) Object.DestroyImmediate(explicitClone);
                if (clone2 != null) Object.DestroyImmediate(clone2);
                if (clone1 != null) Object.DestroyImmediate(clone1);
                Object.DestroyImmediate(explicitCopyGo);
                Object.DestroyImmediate(explicitGo);
                Object.DestroyImmediate(copyGo);
                Object.DestroyImmediate(srcGo);
            }
        }

        [Fact]
        public void SerializedObject_ExposesAndAppliesPhysicalCameraProperties()
        {
            var go = new GameObject("SerializedPhysCam");
            var rt = new RenderTexture(316, 312, 24);
            try
            {
                var cam = go.AddComponent<Camera>();
                cam.targetTexture = rt;

                var so = new SerializedObject(cam);
                var modeProp = so.FindProperty("m_projectionMatrixMode");
                var gateProp = so.FindProperty("m_GateFitMode");
                var focalProp = so.FindProperty("m_FocalLength");
                var sensorProp = so.FindProperty("m_SensorSize");
                var shiftProp = so.FindProperty("m_LensShift");

                Assert.NotNull(modeProp);
                Assert.NotNull(gateProp);
                Assert.NotNull(focalProp);
                Assert.NotNull(sensorProp);
                Assert.NotNull(shiftProp);

                Assert.Equal(1, modeProp.intValue);
                Assert.Equal((int)Camera.GateFitMode.Horizontal, gateProp.intValue);
                Assert.Equal(50f, focalProp.floatValue, 4);
                Assert.Equal(new Vector2(36f, 24f), sensorProp.vector2Value);
                Assert.Equal(Vector2.zero, shiftProp.vector2Value);

                modeProp.intValue = 2;
                gateProp.intValue = (int)Camera.GateFitMode.Vertical;
                focalProp.floatValue = 221.57365f;
                sensorProp.vector2Value = new Vector2(36.5f, 24f);
                shiftProp.vector2Value = new Vector2(0f, -0.59f);
                Assert.True(so.ApplyModifiedProperties());

                Assert.True(cam.usePhysicalProperties);
                Assert.Equal(Camera.GateFitMode.Vertical, cam.gateFit);
                Assert.Equal(221.57365f, cam.focalLength, 4);
                Assert.Equal(new Vector2(36.5f, 24f), cam.sensorSize);
                Assert.Equal(new Vector2(0f, -0.59f), cam.lensShift);
                Assert.Equal(Camera.FocalLengthToFieldOfView(221.57365f, 24f), cam.fieldOfView, 4);

                so.Update();
                Assert.Equal(cam.fieldOfView, so.FindProperty("field of view").floatValue, 4);
                so.FindProperty("m_GateFitMode").intValue = (int)Camera.GateFitMode.Horizontal;
                Assert.True(so.ApplyModifiedProperties());
                Assert.Equal(Camera.GateFitMode.Horizontal, cam.gateFit);

                var physicalProj = cam.projectionMatrix;
                Assert.InRange(physicalProj.m12, -0.787f, -0.785f);

                // Control: switching m_projectionMatrixMode back to 1 disables physical projection and removes lens shift.
                so.Update();
                so.FindProperty("m_projectionMatrixMode").intValue = 1;
                Assert.True(so.ApplyModifiedProperties());
                Assert.False(cam.usePhysicalProperties);
                Assert.Equal(0f, cam.projectionMatrix.m12, 5);
                Assert.True(cam.projectionMatrix.m11 > physicalProj.m11 * 1.4f,
                    $"Expected plain FOV m11 ({cam.projectionMatrix.m11}) to be much larger than Horizontal-fit physical m11 ({physicalProj.m11})");

                // Mode 0 written through SerializedObject persists in WriteSerialized.
                so.Update();
                so.FindProperty("m_projectionMatrixMode").intValue = 0;
                Assert.True(so.ApplyModifiedProperties());
                Assert.False(cam.usePhysicalProperties);
                Assert.Equal(0, SerializeCamera(cam).Int("m_projectionMatrixMode", -1));
            }
            finally
            {
                Undo.ClearAll();
                rt.Release();
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void OffscreenRenderTexture_PhysicalCameraProjection_IndependentOfScreenAspect()
        {
            int prevW = Screen.width;
            int prevH = Screen.height;
            var go = new GameObject("OffscreenPhysCam");
            var rt = new RenderTexture(316, 312, 24);
            try
            {
                var cam = go.AddComponent<Camera>();
                cam.ReadSerialized(PhysicalCameraBody(projectionMode: 2), new NullResolver());
                cam.targetTexture = rt;

                // Wide desktop viewport vs portrait viewport must produce identical offscreen RT physical projection
                // (matches the Unity 6000.0.71f1 Editor, tests/projects/graphics physicalProjection316x312Horizontal).
                Screen.Update(1600, 900);
                var wideProj = cam.projectionMatrix;
                float wideFov = cam.GetGateFittedFieldOfView();
                Vector2 wideShift = cam.GetGateFittedLensShift();

                Screen.Update(540, 960);
                var portraitProj = cam.projectionMatrix;
                float portraitFov = cam.GetGateFittedFieldOfView();
                Vector2 portraitShift = cam.GetGateFittedLensShift();

                Assert.Equal(316f / 312f, cam.aspect, 5);
                Assert.Equal(wideProj, portraitProj);
                Assert.Equal(wideFov, portraitFov, 5);
                Assert.Equal(wideShift, portraitShift);

                Assert.InRange(portraitProj.m00, 12.140f, 12.142f);
                Assert.InRange(portraitProj.m11, 12.295f, 12.298f);
                Assert.InRange(portraitProj.m12, -0.787f, -0.785f);
                Assert.InRange(portraitFov, 9.295f, 9.302f);
                Assert.InRange(portraitShift.y, -0.394f, -0.392f);

                // Control: disabling physical properties switches back to plain vertical FOV (~1.5x zoom, zero lens shift).
                cam.usePhysicalProperties = false;
                var nonPhysProj = cam.projectionMatrix;
                Assert.Equal(0f, nonPhysProj.m12, 5);
                Assert.InRange(nonPhysProj.m11 / portraitProj.m11, 1.49f, 1.51f);
            }
            finally
            {
                Screen.Update(prevW, prevH);
                Screen.ConsumeSizeChanged();
                rt.Release();
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(go);
            }
        }
    }
}
