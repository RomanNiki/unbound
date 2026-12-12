using System;
using Unbound.Runtime;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.Tilemaps;
using Xunit;

namespace UnityEngine.Tests
{
    public sealed class MaterialMemoryTests : IDisposable
    {
        const string PlainShader = "Shader \"Tests/MaterialMemory\" { Properties { _Parameter (\"P\", Float) = 0.5 } SubShader { Pass {} } }";
        readonly GraphicsDeviceProfile m_PreviousDevice = GraphicsDeviceProfile.Current;
        readonly string m_PreviousThreading = GraphicsDeviceProfile.CurrentThreadingMode.ToString();

        public MaterialMemoryTests() => GraphicsDeviceProfile.Select("Metal");

        public void Dispose() => GraphicsDeviceProfile.Select(m_PreviousDevice.Type.ToString(), m_PreviousThreading);

        static Shader CreateShader(string source, string name = "Tests/MaterialMemory")
        {
            var shader = Shader.Create(name, 2000);
            BuiltinShaders.ApplySource(shader, source);
            return shader;
        }

        [Fact]
        public void AnUnmeasuredWriteLeavesTheExistingPropertyBehaviorAndReportsUnknownSize()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(PlainShader);
            var material = new Material(shader);
            try
            {
                Assert.Equal(1864, Profiler.GetRuntimeMemorySizeLong(material));
                material.SetFloat("_Parameter", 8f);
                Assert.Equal(8f, material.GetFloat("_Parameter"));
                Assert.Equal(1864, Profiler.GetRuntimeMemorySizeLong(material));
                var matrix = Matrix4x4.Translate(new Vector3(1, 2, 3));
                material.SetMatrix("_MeasuredMatrix", matrix);
                Assert.Equal(matrix, material.GetMatrix("_MeasuredMatrix"));
                Assert.Equal(2016, Profiler.GetRuntimeMemorySizeLong(material));
                material.SetPropertyLock("_Parameter", true);
                Assert.True(material.IsPropertyLocked("_Parameter"));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material));
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }

        [Theory]
        [InlineData("Shader \"Tests/MaterialMemory\" { Properties { _Known (\"P\", Float) = 0.5 _Unknown (\"Q\", CustomType) = 3 } SubShader { Pass {} } }")]
        [InlineData("Shader \"Tests/MaterialMemory\" { Properties { _Known (\"P\", Float) = 0.5")]
        public void APartialShaderPropertyLayoutIsNotUsedForTheProfiler(string source)
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(source);
            var material = new Material(shader);
            try
            {
                Assert.Equal(0.5f, material.GetFloat("_Known"));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material));
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void TextureCompanionCollisionAndNoPropertiesShadersAreMeasured()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            const string collideSource = "Shader \"Tests/MaterialMemoryCollide\" { Properties { _T (\"T\", 2D) = \"white\" {} _T_ST (\"ST\", Vector) = (1, 1, 0, 0) } SubShader { Pass {} } }";
            const string noPropsSource = "Shader \"Tests/MaterialMemoryNoProps\" { SubShader { Pass {} } }";
            var collideShader = CreateShader(collideSource, "Tests/MaterialMemoryCollide");
            var noPropsShader = CreateShader(noPropsSource, "Tests/MaterialMemoryNoProps");
            var collideMat = new Material(collideShader);
            var noPropsMat = new Material(noPropsShader);
            try
            {
                Assert.Equal(2096, Profiler.GetRuntimeMemorySizeLong(collideMat));
                collideMat.SetFloat("_ColExtra", 1f);
                Assert.Equal(2244, Profiler.GetRuntimeMemorySizeLong(collideMat));
                Assert.Equal(1832, Profiler.GetRuntimeMemorySizeLong(noPropsMat));
            }
            finally
            {
                Object.DestroyImmediate(noPropsMat);
                Object.DestroyImmediate(collideMat);
                Object.DestroyImmediate(noPropsShader);
                Object.DestroyImmediate(collideShader);
            }
        }

        [Theory]
        [InlineData("Shader \"Tests/MaterialMemory\" { SubShader { Pass { HLSLPROGRAM\n#if 0\nProperties { _Bogus (\"Bogus\", Float) = 1 }\n#endif\nENDHLSL\n} } }")]
        public void AnAmbiguousPropertyLayoutDoesNotReportAnEstimatedSize(string source)
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(source);
            var material = new Material(shader);
            try { Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material)); }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void AssigningAndClearingLocalKeywordsLeavesTheReservationUnmeasured()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(PlainShader);
            var material = new Material(shader);
            try
            {
                Assert.Equal(1864, Profiler.GetRuntimeMemorySizeLong(material));
                var keyword = new LocalKeyword(shader, "MATERIAL_MEMORY_KEYWORD");
                material.enabledKeywords = new[] { keyword };
                Assert.True(material.IsKeywordEnabled(keyword));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material));
                material.enabledKeywords = Array.Empty<LocalKeyword>();
                Assert.False(material.IsKeywordEnabled(keyword));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material));
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void APropertyBlockDrawCopyHasNoProfilerModelBeforeOrAfterReset()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            const string source = "Shader \"Tests/MaterialMemory\" { Properties { _Integer (\"I\", Integer) = 2 } SubShader { Pass {} } }";
            var shader = CreateShader(source);
            var original = new Material(shader);
            var owner = new GameObject();
            try
            {
                var renderer = owner.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = original;
                var block = new MaterialPropertyBlock();
                block.SetInteger("_Integer", 7);
                renderer.SetPropertyBlock(block);
                var copy = renderer.DrawnMaterial(0, original);
                Assert.NotSame(original, copy);
                Assert.Equal(7, copy.GetInteger("_Integer"));
                Assert.Equal(1864, Profiler.GetRuntimeMemorySizeLong(original));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(copy));
                block.SetInteger("_Integer", 11);
                renderer.SetPropertyBlock(block);
                Assert.Same(copy, renderer.DrawnMaterial(0, original));
                Assert.Equal(11, copy.GetInteger("_Integer"));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(copy));
            }
            finally
            {
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(original);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void AReparsedShaderLayoutIsOnlyMeasuredForNewMaterials()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(PlainShader);
            var original = new Material(shader);
            try
            {
                Assert.Equal(1864, Profiler.GetRuntimeMemorySizeLong(original));
                const string updated = "Shader \"Tests/MaterialMemory\" { Properties { _Parameter (\"P\", Color) = (0, 0, 0, 1) } SubShader { Pass {} } }";
                BuiltinShaders.ApplySource(shader, updated);
                var fresh = new Material(shader);
                try
                {
                    Assert.Equal(1888, Profiler.GetRuntimeMemorySizeLong(fresh));
                    Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(original));
                }
                finally { Object.DestroyImmediate(fresh); }
            }
            finally
            {
                Object.DestroyImmediate(original);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void ARendererOwnedCopyKeepsItsOwnValueAndAnUnmeasuredAllocation()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(PlainShader);
            var source = new Material(shader);
            var owner = new GameObject();
            try
            {
                source.SetFloat("_Parameter", 8f);
                var renderer = owner.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = source;
                var own = renderer.material;
                Assert.NotSame(source, own);
                Assert.Equal(8f, own.GetFloat("_Parameter"));
                own.SetFloat("_Parameter", 10f);
                Assert.Equal(8f, source.GetFloat("_Parameter"));
                Assert.Equal(1864, Profiler.GetRuntimeMemorySizeLong(source));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(own));
            }
            finally
            {
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void CollectingAPropertyBlockDrawLeavesTheSourcePending()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(PlainShader);
            var source = new Material(shader);
            var instance = Object.Instantiate(source);
            var owner = new GameObject();
            try
            {
                var renderer = owner.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = instance;
                var block = new MaterialPropertyBlock();
                block.SetFloat("_Parameter", 4f);
                renderer.SetPropertyBlock(block);
                var drawn = renderer.DrawnMaterial(0, instance);
                Assert.Equal(4f, drawn.GetFloat("_Parameter"));
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(instance));
                drawn.Sync(profileDraw: false);
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(instance));
                drawn.MarkProfilerDrawEmitted();
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(instance));
                Assert.Equal(0.5f, instance.GetFloat("_Parameter"));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(instance));
            }
            finally
            {
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(instance);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void AVisibleTilemapDrawConsumesThePendingMaterialBehindItsBlock()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(PlainShader);
            var source = new Material(shader);
            var material = Object.Instantiate(source);
            var texture = new Texture2D(8, 8);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 8, 8), Vector2.zero, 8, 0, SpriteMeshType.FullRect);
            var tile = ScriptableObject.CreateInstance<Tile>();
            var grid = new GameObject("Grid", typeof(Grid));
            var owner = new GameObject("Tilemap", typeof(Tilemap), typeof(TilemapRenderer)) { layer = 28 };
            owner.transform.SetParent(grid.transform, false);
            var cameraObject = new GameObject("Camera", typeof(Camera));
            var target = new RenderTexture(8, 8, 16);
            try
            {
                var renderer = owner.GetComponent<TilemapRenderer>();
                renderer.sharedMaterial = material;
                var block = new MaterialPropertyBlock();
                block.SetFloat("_Parameter", 4f);
                renderer.SetPropertyBlock(block);
                tile.sprite = sprite;
                owner.GetComponent<Tilemap>().SetTile(Vector3Int.zero, tile);
                var camera = cameraObject.GetComponent<Camera>();
                camera.enabled = false;
                cameraObject.transform.position = new Vector3(0f, 0f, -5f);
                camera.targetTexture = target;
                camera.cullingMask = 0;
                camera.Render();
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(material));
                camera.cullingMask = 1 << owner.layer;
                camera.Render();
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material));
                Assert.Equal(0.5f, material.GetFloat("_Parameter"));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material));
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(grid);
                Object.DestroyImmediate(tile);
                Object.DestroyImmediate(sprite);
                Object.DestroyImmediate(texture);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void ShaderLodCanRejectAnUploadedMaterialBeforeItsFirstDraw()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            const string declarations = "{\"found\":true,\"subshaders_known\":true,\"subshaders\":[{\"tags\":[],\"passes\":[{\"name\":\"P\",\"tags\":[]}],\"lod\":100,\"runs\":true}]}";
            const string noPasses = "{\"found\":false,\"known\":true,\"shader\":\"\",\"tags\":{},\"passes\":[]}";
            const string onePass = "{\"found\":true,\"known\":true,\"shader\":\"Tests/MaterialMemory\",\"tags\":{},\"passes\":[{\"name\":\"P\",\"tags\":{}}]}";
            ShaderDeclarations.ResetForTests();
            ShaderPassInfo.ResetForTests();
            ShaderDeclarations.s_FrameForTests = 1;
            ShaderDeclarations.s_CallForTests = (_, _) => declarations;
            ShaderPassInfo.s_CallForTests = name => name.EndsWith("|lod=50", StringComparison.Ordinal) ? noPasses : onePass;
            var shader = CreateShader(PlainShader);
            var source = new Material(shader);
            var material = Object.Instantiate(source);
            var direct = Object.Instantiate(source);
            var owner = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var cameraObject = new GameObject("Camera", typeof(Camera));
            var target = new RenderTexture(8, 8, 16);
            try
            {
                owner.layer = 28;
                owner.GetComponent<MeshRenderer>().sharedMaterial = material;
                var camera = cameraObject.GetComponent<Camera>();
                camera.enabled = false;
                cameraObject.transform.position = new Vector3(0f, 0f, -5f);
                camera.targetTexture = target;
                camera.cullingMask = 1 << owner.layer;
                shader.maximumLOD = 50;
                Assert.True(shader.IsLodHidden);
                camera.Render();
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(material));
                _ = direct.SetPass(0);
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(direct));
                shader.maximumLOD = 100;
                Assert.False(shader.IsLodHidden);
                camera.Render();
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material));
            }
            finally
            {
                Immediate.PassMaterial = null;
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(direct);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(shader);
                ShaderDeclarations.s_CallForTests = null;
                ShaderDeclarations.s_FrameForTests = null;
                ShaderDeclarations.ResetForTests();
                ShaderPassInfo.ResetForTests();
            }
        }

        [Fact]
        public void AnInstantiatedMaterialKeepsItsHeaderUntilAPropertyQuery()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(PlainShader);
            var source = new Material(shader);
            source.SetFloat("_Parameter", 8f);
            var instance = Object.Instantiate(source);
            try
            {
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(instance));
                instance.renderQueue = 2200;
                Assert.Same(shader, instance.shader);
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(instance));
                Assert.True(instance.HasFloat("_Parameter"));
                Assert.Equal(1864, Profiler.GetRuntimeMemorySizeLong(instance));
                Assert.Equal(8f, instance.GetFloat("_Parameter"));
                Assert.Equal(1864, Profiler.GetRuntimeMemorySizeLong(source));
            }
            finally
            {
                Object.DestroyImmediate(instance);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(shader);
            }
        }

        [Theory]
        [InlineData("Metal", 1832L, 1416L, 1864L, 608L, 1040L)]
        [InlineData("OpenGLCore", 2072L, 1656L, 2104L, 848L, 1280L)]
        [InlineData("Vulkan", 2072L, 1656L, 2104L, 848L, 1280L)]
        public void MeasuredGraphicsDevicesReportTheirInitializedAndPendingMaterialBases(
            string device, long emptyBase, long pendingHeader, long singleFloatTotal,
            long persistentPending, long persistentSingleFloatTotal)
        {
            GraphicsDeviceProfile.Select(device);
            using var release = TestRelease.Pin(TestRelease.Measured);
            const string emptyShaderSource = "Shader \"Tests/MaterialMemoryEmpty\" { Properties { } SubShader { Pass {} } }";
            var emptyShader = CreateShader(emptyShaderSource, "Tests/MaterialMemoryEmpty");
            var floatShader = CreateShader(PlainShader);
            var emptyMaterial = new Material(emptyShader);
            var floatMaterial = new Material(floatShader);
            var pendingInstance = Object.Instantiate(floatMaterial);
            Material persistent = null;
            try
            {
                Assert.Equal(emptyBase, Profiler.GetRuntimeMemorySizeLong(emptyMaterial));
                Assert.Equal(singleFloatTotal, Profiler.GetRuntimeMemorySizeLong(floatMaterial));
                Assert.Equal(pendingHeader, Profiler.GetRuntimeMemorySizeLong(pendingInstance));
                Assert.True(pendingInstance.HasFloat("_Parameter"));
                Assert.Equal(singleFloatTotal, Profiler.GetRuntimeMemorySizeLong(pendingInstance));

                var body = TestYaml.DocumentBody("%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: DevicePersistent\n  m_Shader: {fileID: 4800000, guid: 11111111111111111111111111111111, type: 3}\n");
                persistent = new Material { IsPersistentAsset = true };
                persistent.ReadSerialized(body, new SingleShaderResolver(floatShader));
                Assert.Equal(persistentPending, Profiler.GetRuntimeMemorySizeLong(persistent));
                Assert.True(persistent.HasFloat("_Parameter"));
                Assert.Equal(persistentSingleFloatTotal, Profiler.GetRuntimeMemorySizeLong(persistent));
            }
            finally
            {
                if (persistent != null)
                {
                    persistent.IsPersistentAsset = false;
                    Object.DestroyImmediate(persistent);
                }
                Object.DestroyImmediate(pendingInstance);
                Object.DestroyImmediate(floatMaterial);
                Object.DestroyImmediate(emptyMaterial);
                Object.DestroyImmediate(floatShader);
                Object.DestroyImmediate(emptyShader);
            }
        }

        sealed class SingleShaderResolver : IReferenceResolver
        {
            readonly Shader m_Shader;
            internal SingleShaderResolver(Shader shader) => m_Shader = shader;
            public Object Resolve(ObjectRef reference, Type expected) => m_Shader;
        }

        [Fact]
        public void VariantsKeywordsPassesSwapsAndPersistentAssetsFollowMeasuredRules()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            const string richSource = "Shader \"Tests/MaterialMemoryRich\" { Properties { _F (\"F\", Float) = 1 _I (\"I\", Integer) = 2 _C (\"C\", Color) = (1,0,0,1) _V (\"V\", Vector) = (1,2,3,4) _T (\"T\", 2D) = \"white\" {} } SubShader { Pass {} } }";
            const string pairSource = "Shader \"Tests/MaterialMemoryPair\" { Properties { _F (\"F\", Float) = 1 _G (\"G\", Float) = 2 } SubShader { Pass {} } }";
            const string richDecls = "{\"found\":true,\"builtin\":false,\"subshaders_known\":true,\"keywords_known\":true,\"transient\":false,\"reason\":\"\",\"subshaders\":[],\"keywords\":[{\"name\":\"_FEAT_A\",\"local\":true,\"dynamic\":false}]}";
            const string pairDecls = "{\"found\":true,\"builtin\":false,\"subshaders_known\":true,\"keywords_known\":true,\"transient\":false,\"reason\":\"\",\"subshaders\":[],\"keywords\":[]}";
            ShaderDeclarations.ResetForTests();
            ShaderDeclarations.s_FrameForTests = 1;
            ShaderDeclarations.s_CallForTests = (_, json) => json.Contains("Tests/MaterialMemoryRich", StringComparison.Ordinal) ? richDecls : pairDecls;
            var richShader = CreateShader(richSource, "Tests/MaterialMemoryRich");
            var pairShader = CreateShader(pairSource, "Tests/MaterialMemoryPair");
            var mat = new Material(richShader);
            var variant = new Material(mat);
            Material persistent = null;
            Material runtimeFlipped = null;
            try
            {
                Assert.Equal(2272, Profiler.GetRuntimeMemorySizeLong(mat));
                mat.SetFloat("_Extra", 1f);
                Assert.Equal(2508, Profiler.GetRuntimeMemorySizeLong(mat));
                mat.shader = pairShader;
                Assert.Equal(2304, Profiler.GetRuntimeMemorySizeLong(mat));
                mat.shader = richShader;
                Assert.Equal(2492, Profiler.GetRuntimeMemorySizeLong(mat));

                mat.EnableKeyword("_FEAT_A");
                Assert.Equal(2532, Profiler.GetRuntimeMemorySizeLong(mat));
                mat.EnableKeyword("_LONG_UNKNOWN_KEYWORD_EXCEEDING_31_BYTES_01234");
                Assert.Equal(2532 + 80 + 94, Profiler.GetRuntimeMemorySizeLong(mat));
                mat.DisableKeyword("_LONG_UNKNOWN_KEYWORD_EXCEEDING_31_BYTES_01234");
                Assert.Equal(2532 + 80, Profiler.GetRuntimeMemorySizeLong(mat));
                mat.SetShaderPassEnabled("Pass1", false);
                Assert.Equal(2532 + 84, Profiler.GetRuntimeMemorySizeLong(mat));
                mat.SetOverrideTag("RenderType", "Transparent");
                Assert.Equal(2532 + 84, Profiler.GetRuntimeMemorySizeLong(mat));

                variant.parent = mat;
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(variant));
                _ = variant.GetFloat("_F");
                Assert.Equal(2272, Profiler.GetRuntimeMemorySizeLong(variant));
                variant.SetFloat("_F", 9f);
                variant.RevertPropertyOverride("_F");
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(variant));
                _ = variant.GetFloat("_F");
                Assert.Equal(2272, Profiler.GetRuntimeMemorySizeLong(variant));
                variant.parent = null;
                Assert.Equal(2272, Profiler.GetRuntimeMemorySizeLong(variant));

                var body = TestYaml.DocumentBody("%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: LoadedRich\n  m_Shader: {fileID: 4800000, guid: 11111111111111111111111111111111, type: 3}\n");
                persistent = new Material { IsPersistentAsset = true };
                persistent.ReadSerialized(body, new SingleShaderResolver(richShader));
                Assert.Equal(608, Profiler.GetRuntimeMemorySizeLong(persistent));
                _ = persistent.GetFloat("_F");
                Assert.Equal(1244, Profiler.GetRuntimeMemorySizeLong(persistent));
                persistent.SetFloat("_AssetExtra", 1f);
                Assert.Equal(1260, Profiler.GetRuntimeMemorySizeLong(persistent));

                // Unmeasured persistence transitions (runtime material flipped persistent) stay unmeasured.
                runtimeFlipped = new Material(richShader);
                Assert.Equal(2272, Profiler.GetRuntimeMemorySizeLong(runtimeFlipped));
                runtimeFlipped.IsPersistentAsset = true;
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(runtimeFlipped));
            }
            finally
            {
                if (runtimeFlipped != null)
                {
                    runtimeFlipped.IsPersistentAsset = false;
                    Object.DestroyImmediate(runtimeFlipped);
                }
                if (persistent != null)
                {
                    persistent.IsPersistentAsset = false;
                    Object.DestroyImmediate(persistent);
                }
                Object.DestroyImmediate(variant);
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(pairShader);
                Object.DestroyImmediate(richShader);
                ShaderDeclarations.s_CallForTests = null;
                ShaderDeclarations.s_FrameForTests = null;
                ShaderDeclarations.ResetForTests();
            }
        }

        [Fact]
        public void DrawPreparedAndUndoRestoredMaterialsStayUnmeasured()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            const string pairSource = "Shader \"Tests/MaterialMemoryPair2\" { Properties { _F (\"F\", Float) = 1 _G (\"G\", Float) = 2 } SubShader { Pass {} } }";
            var shader = CreateShader(PlainShader);
            var pairShader = CreateShader(pairSource, "Tests/MaterialMemoryPair2");
            var source = new Material(shader);
            var drawPrepared = Object.Instantiate(source);
            var copyOfDrawPrepared = (Material)null;
            var undoMat = new Material(shader);
            try
            {
                Assert.Equal(1416, Profiler.GetRuntimeMemorySizeLong(drawPrepared));
                drawPrepared.PrepareProfilerDraw();
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(drawPrepared));
                drawPrepared.parent = source;
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(drawPrepared));
                drawPrepared.parent = null;
                drawPrepared.shader = pairShader;
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(drawPrepared));
                drawPrepared.CopyPropertiesFromMaterial(source);
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(drawPrepared));
                copyOfDrawPrepared = new Material(drawPrepared);
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(copyOfDrawPrepared));

                var snap = undoMat.CaptureUndoSnapshot();
                undoMat.SetFloat("_Extra", 2f);
                undoMat.RestoreUndoSnapshot(snap);
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(undoMat));
            }
            finally
            {
                Object.DestroyImmediate(undoMat);
                Object.DestroyImmediate(copyOfDrawPrepared);
                Object.DestroyImmediate(drawPrepared);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(pairShader);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void FilteredOverrideMaterialInSrpDrawRenderersRealizesStorageOnSubmit()
        {
            GraphicsDeviceProfile.Select("OpenGLCore");
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = CreateShader(PlainShader);
            var source = new Material(shader);
            var overrideMat = Object.Instantiate(source);
            var owner = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var cameraObject = new GameObject("Camera", typeof(Camera));
            var target = new RenderTexture(8, 8, 16);
            try
            {
                owner.layer = 28;
                owner.GetComponent<MeshRenderer>().sharedMaterial = source;
                var camera = cameraObject.GetComponent<Camera>();
                camera.enabled = false;
                cameraObject.transform.position = new Vector3(0f, 0f, -5f);
                camera.targetTexture = target;
                camera.cullingMask = 1 << owner.layer;

                Assert.Equal(1656, Profiler.GetRuntimeMemorySizeLong(overrideMat));
                var context = ScriptableRenderContext.Begin();
                using (context.TrackProfilerDraws())
                {
                    Assert.True(camera.TryGetCullingParameters(out var cullParams));
                    var visible = context.Cull(ref cullParams);
                    var sorting = new SortingSettings(camera) { criteria = SortingCriteria.CommonOpaque };
                    var drawing = new DrawingSettings(new ShaderTagId("SRPDefaultUnlit"), sorting)
                    {
                        overrideMaterial = overrideMat,
                        overrideMaterialPassIndex = 0,
                    };
                    // Layer mask 0 filters out every renderer (count == 0).
                    var filtering = new FilteringSettings(RenderQueueRange.all, 0);
                    context.DrawRenderers(visible, ref drawing, ref filtering);
                    Assert.Equal(1656, Profiler.GetRuntimeMemorySizeLong(overrideMat));
                    context.Submit();
                }
                Assert.Equal(2104, Profiler.GetRuntimeMemorySizeLong(overrideMat));
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(overrideMat);
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(shader);
            }
        }

        [Theory]
        [InlineData("Metal")]
        [InlineData("OpenGLCore")]
        [InlineData("Vulkan")]
        public void AnUnmeasuredReleaseKeepsMaterialAllocationUnknown(string device)
        {
            GraphicsDeviceProfile.Select(device);
            using var release = TestRelease.Pin(TestRelease.Unmeasured);
            var shader = CreateShader(PlainShader);
            var material = new Material(shader);
            try
            {
                Assert.Equal(0.5f, material.GetFloat("_Parameter"));
                Assert.Equal(0, Profiler.GetRuntimeMemorySizeLong(material));
            }
            finally
            {
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }
    }
}
