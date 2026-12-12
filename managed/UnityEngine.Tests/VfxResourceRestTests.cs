using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.VFX;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.VFX;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    public class VfxResourceRestTests
    {
        sealed class CollectingLogHandler : ILogHandler
        {
            readonly List<string> m_Messages;
            public CollectingLogHandler(List<string> messages) => m_Messages = messages;
            public void LogFormat(LogType logType, Object context, string format, params object[] args)
                => m_Messages.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
            public void LogException(Exception exception, Object context)
                => m_Messages.Add(exception?.ToString() ?? "");
        }

        static (VisualEffectResource res, VisualEffectAsset asset, GameObject go, VisualEffect vfx, Texture2D tex, Mesh mesh) BuildTestVfx()
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false) { name = "VfxTestTex" };
            var mesh = new Mesh { name = "VfxTestMesh" };
            var curve = new AnimationCurve(new Keyframe(0f, 0.25f), new Keyframe(1f, 0.75f));
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(Color.red, 0f), new GradientColorKey(Color.blue, 1f) },
                new[] { new GradientAlphaKey(0.5f, 0f), new GradientAlphaKey(1f, 1f) });
            var mat4 = new Matrix4x4(
                new Vector4(1, 2, 3, 4),
                new Vector4(5, 6, 7, 8),
                new Vector4(9, 10, 11, 12),
                new Vector4(13, 14, 15, 16));

            var exprs = new VFXExpressionDesc[]
            {
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Boolean } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Int32 } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Uint32 } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Float } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Float2 } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Float3 } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Float4 } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Matrix4x4 } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Texture2D } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Mesh } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Curve } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.ColorGradient } },
                new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Float } },
            };
            var values = new VFXExpressionValueContainerDesc[]
            {
                new VFXExpressionValueContainerDesc<bool> { expressionIndex = 0, value = true },
                new VFXExpressionValueContainerDesc<int> { expressionIndex = 1, value = -42 },
                new VFXExpressionValueContainerDesc<uint> { expressionIndex = 2, value = 77u },
                new VFXExpressionValueContainerDesc<float> { expressionIndex = 3, value = 3.5f },
                new VFXExpressionValueContainerDesc<Vector2> { expressionIndex = 4, value = new Vector2(1.5f, 2.5f) },
                new VFXExpressionValueContainerDesc<Vector3> { expressionIndex = 5, value = new Vector3(4f, 5f, 6f) },
                new VFXExpressionValueContainerDesc<Vector4> { expressionIndex = 6, value = new Vector4(7f, 8f, 9f, 10f) },
                new VFXExpressionValueContainerDesc<Matrix4x4> { expressionIndex = 7, value = mat4 },
                new VFXExpressionObjectValueContainerDesc<Texture> { expressionIndex = 8, instanceID = tex.GetInstanceID() },
                new VFXExpressionObjectValueContainerDesc<Mesh> { expressionIndex = 9, instanceID = mesh.GetInstanceID() },
                new VFXExpressionValueContainerDesc<AnimationCurve> { expressionIndex = 10, value = curve },
                new VFXExpressionValueContainerDesc<Gradient> { expressionIndex = 11, value = grad },
                new VFXExpressionValueContainerDesc<float> { expressionIndex = 12, value = 1.5f },
            };
            var sheet = new VFXExpressionSheet
            {
                expressions = exprs,
                expressionsPerSpawnEventAttribute = Array.Empty<VFXExpressionDesc>(),
                values = values,
                exposed = new[]
                {
                    new VFXExposedMapping { mapping = new VFXMapping { name = "ExpFloat", index = 3 }, space = VFXSpace.None },
                    new VFXExposedMapping { mapping = new VFXMapping { name = "ExpOverridden", index = 12 }, space = VFXSpace.None },
                },
            };

            var res = new VisualEffectResource();
            res.SetRuntimeData(sheet, Array.Empty<VFXEditorSystemDesc>(), Array.Empty<VFXEventDesc>(),
                Array.Empty<VFXGPUBufferDesc>(), Array.Empty<VFXCPUBufferDesc>(), Array.Empty<VFXTemporaryGPUBufferDesc>(),
                Array.Empty<VFXShaderSourceDesc>(), ShadowCastingMode.Off, MotionVectorGenerationMode.Camera,
                VFXInstancingDisabledReason.None, 3u);

            // Mirror VisualEffectImports.Build: resource.m_Data remains unsealed while asset.m_Data is a sealed copy.
            var asset = VisualEffectAsset.Create();
            asset.m_Data = new VisualEffectCompiledData
            {
                Expressions = res.m_Data.Expressions,
                ExpressionsPerSpawnEventAttribute = res.m_Data.ExpressionsPerSpawnEventAttribute,
                Values = (Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc[])res.m_Data.Values.Clone(),
                Exposed = res.m_Data.Exposed,
                Systems = res.m_Data.Systems,
                Events = res.m_Data.Events,
                GpuBuffers = res.m_Data.GpuBuffers,
                CpuBuffers = res.m_Data.CpuBuffers,
                CpuInitialWords = res.m_Data.CpuInitialWords,
                TemporaryBuffers = res.m_Data.TemporaryBuffers,
                ShadowCastingMode = res.m_Data.ShadowCastingMode,
                MotionVectorGenerationMode = res.m_Data.MotionVectorGenerationMode,
                InstancingDisabledReason = res.m_Data.InstancingDisabledReason,
                CompiledVersion = res.m_Data.CompiledVersion,
            };
            asset.m_Data.Seal();
            res.m_Object = asset;

            var go = new GameObject("VfxUnitTestGo");
            var vfx = go.AddComponent<VisualEffect>();
            vfx.visualEffectAsset = asset;
            return (res, asset, go, vfx, tex, mesh);
        }

        [Fact]
        public void GetExpression_AllTwelveTypesAndErrors_MatchMeasured()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var (res, asset, go, vfx, tex, mesh) = BuildTestVfx();
                try
                {
                    Assert.True(VisualEffectUtility.GetExpressionBool(vfx, 0));
                    Assert.Equal(-42, VisualEffectUtility.GetExpressionInt(vfx, 1));
                    Assert.Equal(77u, VisualEffectUtility.GetExpressionUInt(vfx, 2));
                    Assert.Equal(3.5f, VisualEffectUtility.GetExpressionFloat(vfx, 3));
                    Assert.Equal(new Vector2(1.5f, 2.5f), VisualEffectUtility.GetExpressionVector2(vfx, 4));
                    Assert.Equal(new Vector3(4f, 5f, 6f), VisualEffectUtility.GetExpressionVector3(vfx, 5));
                    Assert.Equal(new Vector4(7f, 8f, 9f, 10f), VisualEffectUtility.GetExpressionVector4(vfx, 6));
                    Assert.Equal(16f, VisualEffectUtility.GetExpressionMatrix4x4(vfx, 7).m33);
                    Assert.Same(tex, VisualEffectUtility.GetExpressionTexture(vfx, 8));
                    Assert.Same(mesh, VisualEffectUtility.GetExpressionMesh(vfx, 9));
                    var c = VisualEffectUtility.GetExpressionAnimationCurve(vfx, 10);
                    Assert.Equal(2, c.length);
                    Assert.Equal(0.25f, c.keys[0].value);
                    var g = VisualEffectUtility.GetExpressionGradient(vfx, 11);
                    Assert.Equal(2, g.colorKeys.Length);
                    Assert.Equal(0.5f, g.alphaKeys[0].alpha);

                    Assert.Throws<ArgumentNullException>(() => VisualEffectUtility.GetExpressionFloat(null, 0));
                    Assert.Throws<ArgumentException>(() => VisualEffectUtility.GetExpressionFloat(vfx, 999));
                    Assert.Throws<ArgumentException>(() => VisualEffectUtility.GetExpressionFloat(vfx, 1));
                    Assert.Throws<ArgumentException>(() => VisualEffectUtility.GetExpressionTexture(vfx, 3));
                }
                finally
                {
                    Object.DestroyImmediate(go);
                    Object.DestroyImmediate(asset);
                    Object.DestroyImmediate(res);
                    Object.DestroyImmediate(tex);
                    Object.DestroyImmediate(mesh);
                }
            }
        }

        [Fact]
        public void SetValueSheet_ValidationLegacyCloneAndPartialMerge_MatchMeasured()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var (res, asset, go, vfx, tex, mesh) = BuildTestVfx();
                var tex2 = new Texture2D(2, 2, TextureFormat.RGBA32, false) { name = "VfxTestTex2" };
                var mesh2 = new Mesh { name = "VfxTestMesh2" };
                var go2 = new GameObject("VfxUnitTestGo2");
                try
                {
                    vfx.SetFloat("ExpOverridden", 100f);
                    Assert.Throws<ArgumentNullException>(() => res.SetValueSheet(null));

                    // Atomic validation: null element or unknown container subclass throws without mutating prior entries.
                    Assert.Throws<NullReferenceException>(() => res.SetValueSheet(new VFXExpressionValueContainerDesc[]
                    {
                        new VFXExpressionValueContainerDesc<int> { expressionIndex = 1, value = 555 },
                        null,
                    }));
                    Assert.Equal(-42, VisualEffectUtility.GetExpressionInt(vfx, 1));

                    Assert.Throws<InvalidOperationException>(() => res.SetValueSheet(new VFXExpressionValueContainerDesc[]
                    {
                        new VFXExpressionValueContainerDesc<int> { expressionIndex = 1, value = 666 },
                        new VFXExpressionValueContainerDesc<double> { expressionIndex = 3, value = 1.0 },
                    }));
                    Assert.Equal(-42, VisualEffectUtility.GetExpressionInt(vfx, 1));

                    // Legacy Texture/Mesh containers, GraphicsBuffer no-op, and AnimationCurve/Gradient clone isolation.
                    var curve2 = new AnimationCurve(new Keyframe(0f, 0.9f), new Keyframe(1f, 0.1f));
                    var grad2 = new Gradient();
                    grad2.SetKeys(
                        new[] { new GradientColorKey(Color.green, 0f), new GradientColorKey(Color.yellow, 1f) },
                        new[] { new GradientAlphaKey(0.2f, 0f), new GradientAlphaKey(0.8f, 1f) });

                    res.SetValueSheet(new VFXExpressionValueContainerDesc[]
                    {
                        new VFXExpressionValueContainerDesc<bool> { expressionIndex = 0, value = false },
                        new VFXExpressionValueContainerDesc<int> { expressionIndex = 1, value = 123 },
                        new VFXExpressionValueContainerDesc<uint> { expressionIndex = 2, value = 999u },
                        new VFXExpressionValueContainerDesc<float> { expressionIndex = 3, value = 9.25f },
                        new VFXExpressionValueContainerDesc<Texture> { expressionIndex = 8, value = tex2 },
                        new VFXExpressionValueContainerDesc<Mesh> { expressionIndex = 9, value = mesh2 },
                        new VFXExpressionValueContainerDesc<AnimationCurve> { expressionIndex = 10, value = curve2 },
                        new VFXExpressionValueContainerDesc<Gradient> { expressionIndex = 11, value = grad2 },
                        new VFXExpressionValueContainerDesc<float> { expressionIndex = 12, value = 2.5f },
                        new VFXExpressionValueContainerDesc<GraphicsBuffer> { expressionIndex = 3, value = null },
                    });

                    var storedCurve1 = vfx.Values.GetObject(10);
                    var storedGrad1 = vfx.Values.GetObject(11);
                    Assert.NotSame(curve2, storedCurve1);
                    Assert.NotSame(grad2, storedGrad1);

                    // Post-call caller mutation does not leak into stored constants.
                    curve2.MoveKey(0, new Keyframe(0f, 0.33f));
                    grad2.SetKeys(
                        new[] { new GradientColorKey(Color.black, 0f) },
                        new[] { new GradientAlphaKey(0.99f, 0f) });

                    Assert.False(VisualEffectUtility.GetExpressionBool(vfx, 0));
                    Assert.Equal(123, VisualEffectUtility.GetExpressionInt(vfx, 1));
                    Assert.Equal(999u, VisualEffectUtility.GetExpressionUInt(vfx, 2));
                    Assert.Equal(9.25f, VisualEffectUtility.GetExpressionFloat(vfx, 3));
                    Assert.Equal(9.25f, vfx.GetFloat("ExpFloat"));
                    Assert.Equal(100f, vfx.GetFloat("ExpOverridden"));
                    Assert.Equal(100f, VisualEffectUtility.GetExpressionFloat(vfx, 12));
                    Assert.Same(tex2, VisualEffectUtility.GetExpressionTexture(vfx, 8));
                    Assert.Same(mesh2, VisualEffectUtility.GetExpressionMesh(vfx, 9));
                    Assert.Equal(0.9f, VisualEffectUtility.GetExpressionAnimationCurve(vfx, 10).keys[0].value);
                    Assert.Equal(0.2f, VisualEffectUtility.GetExpressionGradient(vfx, 11).alphaKeys[0].alpha);

                    // Re-passing the same mutated curve/gradient instances yields fresh object references for VFXBakedTexture invalidation.
                    res.SetValueSheet(new VFXExpressionValueContainerDesc[]
                    {
                        new VFXExpressionValueContainerDesc<AnimationCurve> { expressionIndex = 10, value = curve2 },
                        new VFXExpressionValueContainerDesc<Gradient> { expressionIndex = 11, value = grad2 },
                    });
                    Assert.NotSame(storedCurve1, vfx.Values.GetObject(10));
                    Assert.NotSame(storedGrad1, vfx.Values.GetObject(11));
                    Assert.Equal(0.33f, VisualEffectUtility.GetExpressionAnimationCurve(vfx, 10).keys[0].value);
                    Assert.Equal(0.99f, VisualEffectUtility.GetExpressionGradient(vfx, 11).alphaKeys[0].alpha);

                    // Partial SetValueSheet merges into existing sheet for both unsealed res.m_Data and sealed asset.m_Data (live + new VisualEffect + ResetOverride).
                    res.SetValueSheet(new VFXExpressionValueContainerDesc[]
                    {
                        new VFXExpressionValueContainerDesc<float> { expressionIndex = 3, value = 42.5f },
                        new VFXExpressionValueContainerDesc<float> { expressionIndex = 12, value = 7.5f },
                        // Type-mismatched container at float expression 12 is skipped cleanly without throwing or corrupting slots.
                        new VFXExpressionValueContainerDesc<Matrix4x4> { expressionIndex = 12, value = Matrix4x4.identity },
                    });

                    // Verify unsealed res.m_Data (distinct from sealed asset.m_Data) also received the merged update.
                    Assert.NotSame(res.m_Data, asset.m_Data);
                    Assert.Empty(res.m_Data.ConstantOf);
                    var resExpr3 = Array.Find(res.m_Data.Values, d => d != null && d.expressionIndex == 3) as Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<float>;
                    var resExpr1 = Array.Find(res.m_Data.Values, d => d != null && d.expressionIndex == 1) as Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<int>;
                    Assert.NotNull(resExpr3);
                    Assert.Equal(42.5f, resExpr3.value);
                    Assert.NotNull(resExpr1);
                    Assert.Equal(123, resExpr1.value);

                    Assert.Equal(999u, VisualEffectUtility.GetExpressionUInt(vfx, 2));
                    Assert.Equal(123, VisualEffectUtility.GetExpressionInt(vfx, 1));
                    Assert.Equal(42.5f, VisualEffectUtility.GetExpressionFloat(vfx, 3));
                    vfx.ResetOverride("ExpOverridden");
                    Assert.Equal(7.5f, vfx.GetFloat("ExpOverridden"));

                    var vfx2 = go2.AddComponent<VisualEffect>();
                    vfx2.visualEffectAsset = asset;
                    Assert.Equal(999u, VisualEffectUtility.GetExpressionUInt(vfx2, 2));
                    Assert.Equal(123, VisualEffectUtility.GetExpressionInt(vfx2, 1));
                    Assert.Equal(42.5f, VisualEffectUtility.GetExpressionFloat(vfx2, 3));
                    Assert.Equal(7.5f, VisualEffectUtility.GetExpressionFloat(vfx2, 12));
                    Assert.Same(tex2, VisualEffectUtility.GetExpressionTexture(vfx2, 8));
                    Assert.Same(mesh2, VisualEffectUtility.GetExpressionMesh(vfx2, 9));

                    // Duplicate unsealed Values entry: UpdateValues overwrites the last entry to match Seal().
                    var dupCompiled = new VisualEffectCompiledData
                    {
                        Expressions = VfxDescConverters.ToRuntime(new[] { new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Float } } }),
                        Values = VfxDescConverters.ToRuntimeValues(new VFXExpressionValueContainerDesc[]
                        {
                            new VFXExpressionValueContainerDesc<float> { expressionIndex = 0, value = 1f },
                            new VFXExpressionValueContainerDesc<float> { expressionIndex = 0, value = 2f },
                        }),
                    };
                    dupCompiled.UpdateValues(VfxDescConverters.ToRuntimeValues(new VFXExpressionValueContainerDesc[]
                    {
                        new VFXExpressionValueContainerDesc<float> { expressionIndex = 0, value = 9f },
                    }));
                    dupCompiled.Seal();
                    Assert.Equal(9f, new VisualEffectValues(dupCompiled).GetFloat(0));

                    // SetRuntimeData with legacy <Texture>/<Mesh> containers also loads cleanly via VisualEffectValues.LoadConstant.
                    var legacySheet = new VFXExpressionSheet
                    {
                        expressions = new[]
                        {
                            new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Texture2D } },
                            new VFXExpressionDesc { op = VFXExpressionOperation.Value, data = new[] { 0, 0, 0, (int)VFXValueType.Mesh } },
                        },
                        expressionsPerSpawnEventAttribute = Array.Empty<VFXExpressionDesc>(),
                        values = new VFXExpressionValueContainerDesc[]
                        {
                            new VFXExpressionValueContainerDesc<Texture> { expressionIndex = 0, value = tex2 },
                            new VFXExpressionValueContainerDesc<Mesh> { expressionIndex = 1, value = mesh2 },
                        },
                        exposed = Array.Empty<VFXExposedMapping>(),
                    };
                    var legacyCompiled = VisualEffectResource.CompiledData(legacySheet, Array.Empty<VFXEditorSystemDesc>(), Array.Empty<VFXEventDesc>(),
                        Array.Empty<VFXGPUBufferDesc>(), Array.Empty<VFXCPUBufferDesc>(), Array.Empty<VFXTemporaryGPUBufferDesc>(),
                        ShadowCastingMode.Off, MotionVectorGenerationMode.Camera, VFXInstancingDisabledReason.None, 3u);
                    legacyCompiled.Seal();
                    var legacyVals = new VisualEffectValues(legacyCompiled);
                    Assert.Same(tex2, legacyVals.GetObject(0));
                    Assert.Same(mesh2, legacyVals.GetObject(1));
                }
                finally
                {
                    Object.DestroyImmediate(go2);
                    Object.DestroyImmediate(go);
                    Object.DestroyImmediate(asset);
                    Object.DestroyImmediate(res);
                    Object.DestroyImmediate(tex);
                    Object.DestroyImmediate(mesh);
                    Object.DestroyImmediate(tex2);
                    Object.DestroyImmediate(mesh2);
                }
            }
        }

        [Fact]
        public void VFXManagerResyncMaterials_SyncsLiveRenderersWithoutSetupOrMutatingMaterial()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var mat = new Material(Shader.Find("Hidden/InternalErrorShader")) { name = "VfxResyncMat", renderQueue = 3123 };
                var otherMat = new Material(Shader.Find("Hidden/InternalErrorShader")) { name = "VfxOtherMat" };
                var asset = VisualEffectAsset.Create();
                var otherAsset = VisualEffectAsset.Create();
                var task = new VFXEditorTaskDesc { type = VFXTaskType.ParticleQuadOutput };
                var sys = VfxDescConverters.ToRuntime(new[] { new VFXEditorSystemDesc { type = VFXSystemType.Particle, name = "S0", tasks = new[] { task } } });
                asset.m_Data = new VisualEffectCompiledData
                {
                    Systems = sys,
                    Processors = new Object[][] { new Object[] { mat } },
                };
                asset.m_Data.Seal();
                otherAsset.m_Data = new VisualEffectCompiledData
                {
                    Systems = sys,
                    Processors = new Object[][] { new Object[] { otherMat } },
                };
                otherAsset.m_Data.Seal();

                var go = new GameObject("VfxResyncGo");
                var otherGo = new GameObject("VfxOtherGo");
                int setupCalls = 0;
                var prevSetup = VisualEffectResource.onSetupMaterial;
                VisualEffectResource.onSetupMaterial = (_, _, _) => setupCalls++;
                try
                {
                    var vfx = go.AddComponent<VisualEffect>();
                    vfx.visualEffectAsset = asset;
                    var ren = go.GetComponent<VFXRenderer>();
                    Assert.Single(ren.sharedMaterials);
                    Assert.Same(mat, ren.sharedMaterials[0]);

                    // Diverge non-material renderer settings and clear dirty before ResyncMaterials.
                    ren.shadowCastingMode = ShadowCastingMode.TwoSided;
                    ren.receiveShadows = true;
                    EditorUtility.ClearDirty(ren);

                    var otherVfx = otherGo.AddComponent<VisualEffect>();
                    otherVfx.visualEffectAsset = otherAsset;
                    var otherRen = otherGo.GetComponent<VFXRenderer>();
                    otherRen.m_Materials = Array.Empty<Material>();

                    // Simulate stale renderer material slots and resync only `asset`.
                    ren.m_Materials = Array.Empty<Material>();
                    Assert.Empty(ren.sharedMaterials);

                    UnityEngine.VFX.VFXManager.ResyncMaterials(asset);
                    Assert.Single(ren.sharedMaterials);
                    Assert.Same(mat, ren.sharedMaterials[0]);
                    Assert.Equal(0, setupCalls);
                    Assert.Equal(3123, mat.renderQueue);
                    Assert.Equal(ShadowCastingMode.TwoSided, ren.shadowCastingMode);
                    Assert.True(ren.receiveShadows);
                    Assert.False(EditorUtility.IsDirty(ren));
                    Assert.Empty(otherRen.sharedMaterials);
                }
                finally
                {
                    VisualEffectResource.onSetupMaterial = prevSetup;
                    Object.DestroyImmediate(go);
                    Object.DestroyImmediate(otherGo);
                    Object.DestroyImmediate(asset);
                    Object.DestroyImmediate(otherAsset);
                    Object.DestroyImmediate(mat);
                    Object.DestroyImmediate(otherMat);
                }
            }
        }

        [Fact]
        public void ResourceHelpersAndResyncMaterials_HandleEdgeCases()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            using (AssetDatabase.ListForTests("[{\"guid\":\"11111111111111111111111111111111\",\"path\":\"Assets/Existing.mat\"},{\"guid\":\"22222222222222222222222222222222\",\"path\":\"Assets/Test.vfx\"},{\"guid\":\"33333333333333333333333333333333\",\"path\":\"Assets/Evict.vfx\"}]"))
            {
                var res = new VisualEffectResource();
                var asset = VisualEffectAsset.Create();
                var messages = new List<string>();
                var prevHandler = Debug.unityLogger.logHandler;
                Debug.unityLogger.logHandler = new CollectingLogHandler(messages);
                try
                {
                    res.ValidateAsset();
                    VisualEffectResource.DeleteAtPath("Assets/DoesNotExist.vfx");
                    VisualEffectResource.DeleteAtPath("Assets/Existing.mat");
                    VisualEffectResource.DeleteAtPath("Assets/Test.vfx");
                    res.m_AssetGuid = "22222222222222222222222222222222";
                    Assert.Equal("Assets/Test.vfx", AssetDatabase.GetAssetPath(res));
                    // Deleting the asset from AssetDatabase populates s_DeletedPathByGuid so GUIDToAssetPath
                    // still returns the historical path, while GetAssetPath(res) must return "".
                    var deletedPaths = (Dictionary<string, string>)typeof(AssetDatabase)
                        .GetField("s_DeletedPathByGuid", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                        .GetValue(null);
                    using (AssetDatabase.ListForTests("[]"))
                    {
                        deletedPaths["22222222222222222222222222222222"] = "Assets/Test.vfx";
                        try
                        {
                            Assert.Equal("Assets/Test.vfx", AssetDatabase.GUIDToAssetPath(res.m_AssetGuid));
                            Assert.Equal("", AssetDatabase.GetAssetPath(res));
                        }
                        finally
                        {
                            deletedPaths.Remove("22222222222222222222222222222222");
                        }
                    }
                    // EvictResource immediately detaches SourceObjects from LoadedFile/s_Objects while preserving MainObject.
                    // Also verify SetAssetPath(ownPath) is silent before eviction and logs Stubs.Ignored after eviction.
                    const string evictGuid = "33333333333333333333333333333333";
                    var evictAsset = VisualEffectAsset.Create();
                    var evictRes = new VisualEffectResource { m_Object = evictAsset, m_AssetGuid = evictGuid };
                    try
                    {
                        var evictFile = AssetDatabaseRuntime.Adopt(evictGuid, "Assets/Evict.vfx", evictAsset, VisualEffectImports.AssetFileId);
                        AssetDatabaseRuntime.AddObject(evictFile, evictRes, 11400000L);
                        evictFile.SourceObjects = new HashSet<Object>(ReferenceEqualityComparer.Instance) { evictRes };
                        Assert.True(AssetDatabaseRuntime.TryGetLocation(evictRes, out _, out _));
                        Assert.True(AssetDatabaseRuntime.TryGetLocation(evictAsset, out _, out _));

                        messages.Clear();
                        Stubs.Forget("UnityEditor.VFX.VisualEffectResource.SetAssetPath");
                        evictRes.SetAssetPath("Assets/Evict.vfx");
                        Assert.Empty(messages);

                        VisualEffectImports.EvictResource(evictGuid);
                        Assert.False(AssetDatabaseRuntime.TryGetLocation(evictRes, out _, out _));
                        Assert.True(AssetDatabaseRuntime.TryGetLocation(evictAsset, out _, out _));
                        Assert.Null(evictFile.SourceObjects);

                        messages.Clear();
                        Stubs.Forget("UnityEditor.VFX.VisualEffectResource.SetAssetPath");
                        evictRes.SetAssetPath("Assets/Evict.vfx");
                        Assert.Contains(messages, m => m.Contains("UnityEditor.VFX.VisualEffectResource.SetAssetPath", StringComparison.Ordinal));
                    }
                    finally
                    {
                        AssetDatabaseRuntime.Invalidate(evictGuid);
                        Object.DestroyImmediate(evictRes);
                        Object.DestroyImmediate(evictAsset);
                    }
                    res.m_AssetGuid = null;
                    res.SetAssetPath("Assets/DoesNotExist.vfx");
                    Assert.Contains(messages, m => m.Contains("Invalid path:Assets/DoesNotExist.vfx", StringComparison.Ordinal));

                    // Calling SetAssetPath with another existing unloaded .vfx path emits Stubs.Ignored
                    // without loading/importing the target asset.
                    messages.Clear();
                    Stubs.Forget("UnityEditor.VFX.VisualEffectResource.SetAssetPath");
                    res.SetAssetPath("Assets/Test.vfx");
                    Assert.Contains(messages, m => m.Contains("UnityEditor.VFX.VisualEffectResource.SetAssetPath", StringComparison.Ordinal));
                    Assert.DoesNotContain(messages, m => m.Contains("22222222222222222222222222222222", StringComparison.Ordinal));
                    Assert.False(AssetDatabaseRuntime.IsMainLoaded("22222222222222222222222222222222"));

                    Stubs.Forget("UnityEditor.VFX.VisualEffectResource.SetAssetPath");
                    res.SetAssetPath("Assets/Existing.mat");
                    Assert.Contains(messages, m => m.Contains("UnityEditor.VFX.VisualEffectResource.SetAssetPath", StringComparison.Ordinal));

                    res.ShowGeneratedShaderFile(-1, 0);
                    res.ShowGeneratedShaderFile(999, 0);
                    Assert.Contains(messages, m => m.Contains("Invalid shader source index", StringComparison.Ordinal));

                    res.shaderSources = new[] { new VFXShaderSourceDesc { name = "Pass0", source = "// stub", compute = false } };
                    Stubs.Forget("UnityEditor.VFX.VisualEffectResource.ShowGeneratedShaderFile");
                    res.ShowGeneratedShaderFile(0, 1);
                    Assert.Contains(messages, m => m.Contains("UnityEditor.VFX.VisualEffectResource.ShowGeneratedShaderFile", StringComparison.Ordinal));

                    Assert.Throws<ArgumentNullException>(() => UnityEngine.VFX.VFXManager.ResyncMaterials(null));
                    UnityEngine.VFX.VFXManager.ResyncMaterials(asset);
                }
                finally
                {
                    Debug.unityLogger.logHandler = prevHandler;
                    Stubs.Forget("UnityEditor.VFX.VisualEffectResource.SetAssetPath");
                    Stubs.Forget("UnityEditor.VFX.VisualEffectResource.ShowGeneratedShaderFile");
                    Object.DestroyImmediate(asset);
                    Object.DestroyImmediate(res);
                }
            }
        }

        [Fact]
        public void UnmeasuredRelease_ReportsNotImplementedForAllNewMembers()
        {
            var expectedKeys = new[]
            {
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionBool",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionInt",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionUInt",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionFloat",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionVector2",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionVector3",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionVector4",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionMatrix4x4",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionTexture",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionMesh",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionAnimationCurve",
                "UnityEditor.VFX.VisualEffectUtility.GetExpressionGradient",
                "UnityEditor.VFX.VisualEffectResource.SetValueSheet",
                "UnityEditor.VFX.VisualEffectResource.ValidateAsset",
                "UnityEditor.VFX.VisualEffectResource.DeleteAtPath",
                "UnityEditor.VFX.VisualEffectResource.SetAssetPath",
                "UnityEditor.VFX.VisualEffectResource.ShowGeneratedShaderFile",
                "UnityEngine.VFX.VFXManager.ResyncMaterials",
            };
            foreach (var k in expectedKeys) Stubs.Forget(k);

            var messages = new List<string>();
            var prevHandler = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new CollectingLogHandler(messages);
            var res = new VisualEffectResource();
            try
            {
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    Assert.False(VisualEffectUtility.GetExpressionBool(null, 0));
                    Assert.Equal(0, VisualEffectUtility.GetExpressionInt(null, 0));
                    Assert.Equal(0u, VisualEffectUtility.GetExpressionUInt(null, 0));
                    Assert.Equal(0f, VisualEffectUtility.GetExpressionFloat(null, 0));
                    Assert.Equal(default, VisualEffectUtility.GetExpressionVector2(null, 0));
                    Assert.Equal(default, VisualEffectUtility.GetExpressionVector3(null, 0));
                    Assert.Equal(default, VisualEffectUtility.GetExpressionVector4(null, 0));
                    Assert.Equal(default, VisualEffectUtility.GetExpressionMatrix4x4(null, 0));
                    Assert.Null(VisualEffectUtility.GetExpressionTexture(null, 0));
                    Assert.Null(VisualEffectUtility.GetExpressionMesh(null, 0));
                    Assert.Null(VisualEffectUtility.GetExpressionAnimationCurve(null, 0));
                    Assert.Null(VisualEffectUtility.GetExpressionGradient(null, 0));
                    res.SetValueSheet(null);
                    res.ValidateAsset();
                    VisualEffectResource.DeleteAtPath("Assets/a.vfx");
                    res.SetAssetPath("Assets/a.vfx");
                    res.ShowGeneratedShaderFile(0, 0);
                    UnityEngine.VFX.VFXManager.ResyncMaterials(null);
                }

                foreach (var k in expectedKeys)
                    Assert.Contains(messages, m => m.Contains(k, StringComparison.Ordinal));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                Object.DestroyImmediate(res);
                foreach (var k in expectedKeys) Stubs.Forget(k);
            }
        }
    }
}
