using System;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine;
using Xunit;

namespace Unbound.Tests
{
    /// <summary>The lighting data reply's floats and renderer entries (the values
    /// tests/projects/lightingdatanan records in the Editor).</summary>
    [Collection("Frames")]
    public class LightingDataReplyTests
    {
        static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

        [Fact]
        public void NonFiniteFloatsAreReadByName()
        {
            var values = LightingDataReply.Singles(Json("[0.25, \"Infinity\", \"-Infinity\", \"NaN\", -0.0]"));
            Assert.Equal(0.25f, values[0]);
            Assert.Equal(float.PositiveInfinity, values[1]);
            Assert.Equal(float.NegativeInfinity, values[2]);
            Assert.True(float.IsNaN(values[3]));
            Assert.True(float.IsNegative(values[4]));
            Assert.Throws<FormatException>(() => LightingDataReply.Single(Json("\"inf\"")));
            Assert.Equal(new Vector4(1f, 2f, 0f, 0f), LightingDataReply.Vector(Json("[1, 2]")));
        }

        [Fact]
        public void RendererEntriesKeepProbeLitIndexAndNonFiniteScaleOffset()
        {
            int renderersBefore = RenderRegistry.Renderers.Count;
            var owned = new List<GameObject>();
            LightmapSettings.Reset();
            try
            {
                var file = new LoadedFile();
                MeshRenderer Renderer(long id)
                {
                    var go = new GameObject("r" + id);
                    owned.Add(go);
                    var renderer = go.AddComponent<MeshRenderer>();
                    file.Objects[id] = renderer;
                    return renderer;
                }
                var flat = Renderer(10);
                var probeLit = Renderer(11);
                var unlisted = Renderer(12);
                var lightmapped = Renderer(13);
                var reply = Json(@"{ ""renderers"": [
                    { ""object"": 10, ""prefab"": 0, ""index"": 65534, ""st"": [""Infinity"", ""Infinity"", ""NaN"", ""NaN""], ""indexDynamic"": 65535, ""stDynamic"": [1, 1, 0, 0] },
                    { ""object"": 11, ""prefab"": 0, ""index"": 65534, ""st"": [0.25, 0.25, 0, 0], ""indexDynamic"": 65535, ""stDynamic"": [1, 1, 0, 0] },
                    { ""object"": 12, ""prefab"": 0, ""index"": 65535, ""st"": [1, 1, 0, 0], ""indexDynamic"": 65535, ""stDynamic"": [1, 1, 0, 0] },
                    { ""object"": 13, ""prefab"": 0, ""index"": 0, ""st"": [0.5, 0.5, 0.125, 0], ""indexDynamic"": 65535, ""stDynamic"": [1, 1, 0, 0] } ] }");
                BakedLighting.Read(reply, file);

                Assert.Equal(65534, flat.lightmapIndex);
                var st = flat.lightmapScaleOffset;
                Assert.Equal((float.PositiveInfinity, float.PositiveInfinity), (st.x, st.y));
                Assert.True(float.IsNaN(st.z) && float.IsNaN(st.w));
                Assert.Equal(-1, flat.realtimeLightmapIndex);
                Assert.Equal(65534, probeLit.lightmapIndex);
                Assert.Equal(new Vector4(0.25f, 0.25f, 0f, 0f), probeLit.lightmapScaleOffset);
                Assert.Equal(-1, unlisted.lightmapIndex);
                Assert.Equal(0, lightmapped.lightmapIndex);
                Assert.Equal(new Vector4(0.5f, 0.5f, 0.125f, 0f), lightmapped.lightmapScaleOffset);
            }
            finally
            {
                for (int i = owned.Count - 1; i >= 0; i--)
                    if (owned[i] != null) UnityEngine.Object.DestroyImmediate(owned[i]);
                LightmapSettings.Reset();
            }
            Assert.Equal(renderersBefore, RenderRegistry.Renderers.Count);
        }

        [Fact]
        public void PrefabSourceObjectsFallbackResolvesStrippedPrefabRenderers()
        {
            var owned = new List<GameObject>();
            LightmapSettings.Reset();
            try
            {
                var file = new LoadedFile();
                const long prefabId = 100100000L;
                const long plainSource = 2300001L;
                const long strippedSource = 2300002L;
                const long strippedSceneId = 99887766L; // Distinct from (strippedSource ^ prefabId) & long.MaxValue

                var plainGo = new GameObject("PlainPrefab");
                var strippedGo = new GameObject("StrippedPrefab");
                var collidingGo = new GameObject("CollidingSceneObject");
                owned.Add(plainGo);
                owned.Add(strippedGo);
                owned.Add(collidingGo);
                var plainR = plainGo.AddComponent<MeshRenderer>();
                var strippedR = strippedGo.AddComponent<MeshRenderer>();
                var collidingR = collidingGo.AddComponent<MeshRenderer>();

                file.Objects[(plainSource ^ prefabId) & long.MaxValue] = plainR;
                // Simulate a collision at stripped's XOR ID: PrefabSourceObjects must win over Objects[xorId].
                file.Objects[(strippedSource ^ prefabId) & long.MaxValue] = collidingR;
                file.Objects[strippedSceneId] = strippedR;
                file.PrefabSourceObjects = new Dictionary<(long, long), UnityEngine.Object>
                {
                    [(prefabId, strippedSource)] = strippedR,
                };

                var reply = Json($@"{{ ""renderers"": [
                    {{ ""object"": {plainSource}, ""prefab"": {prefabId}, ""index"": 0, ""st"": [0.5, 0.5, 0, 0], ""indexDynamic"": 65535, ""stDynamic"": [1, 1, 0, 0] }},
                    {{ ""object"": {strippedSource}, ""prefab"": {prefabId}, ""index"": 1, ""st"": [0.25, 0.25, 0.5, 0.25], ""indexDynamic"": 65535, ""stDynamic"": [1, 1, 0, 0] }},
                    {{ ""object"": 999999, ""prefab"": {prefabId}, ""index"": 2, ""st"": [0.1, 0.1, 0, 0], ""indexDynamic"": 65535, ""stDynamic"": [1, 1, 0, 0] }}
                ] }}");

                BakedLighting.Read(reply, file);

                Assert.Equal(0, plainR.lightmapIndex);
                Assert.Equal(new Vector4(0.5f, 0.5f, 0f, 0f), plainR.lightmapScaleOffset);
                Assert.Equal(1, strippedR.lightmapIndex);
                Assert.Equal(new Vector4(0.25f, 0.25f, 0.5f, 0.25f), strippedR.lightmapScaleOffset);
                Assert.Equal(-1, collidingR.lightmapIndex);
            }
            finally
            {
                for (int i = owned.Count - 1; i >= 0; i--)
                    if (owned[i] != null) UnityEngine.Object.DestroyImmediate(owned[i]);
                LightmapSettings.Reset();
            }
        }

        [Fact]
        public void LightProbesClass258ReadSerializedAndReadBuiltSceneOffsetAdditiveLightmaps()
        {
            var owned = new List<UnityEngine.Object>();
            LightmapSettings.Reset();
            try
            {
                // Pre-populate 1 lightmap so additive built-scene loading must offset inline index 0 -> 1.
                var existingTex = new Texture2D(2, 2);
                var builtTex = new Texture2D(2, 2);
                owned.Add(existingTex);
                owned.Add(builtTex);
                LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = existingTex } };

                var shLines = new System.Text.StringBuilder();
                for (int k = 0; k < 27; k++)
                {
                    string prefix = k == 0 ? "  - " : "    ";
                    shLines.Append($"{prefix}sh[{k,2}]: {(k == 0 ? "0.75" : k == 9 ? "0.5" : k == 18 ? "0.25" : "0")}\n");
                }
                string probesYaml = $@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!258 &25800002
LightProbes:
  m_Name: BuiltProbes
  m_Data:
    m_Positions:
    - {{x: 0, y: 1, z: 2}}
    m_Tetrahedralization:
      m_Tetrahedra: []
      m_HullRays: []
  m_BakedCoefficients:
{shLines}  m_BakedLightOcclusion:
  - m_ProbeOcclusionLightIndex: [0, -1, -1, -1]
    m_Occlusion: [0.6, 0, 0, 0]
    m_OcclusionMaskChannel: 00ffffff
";
                var docs = UnityYaml.Parse(probesYaml);
                var probes = (LightProbes)Activator.CreateInstance(typeof(LightProbes), nonPublic: true);
                owned.Add(probes);
                probes.ReadSerialized(docs[0].Body, null);
                Assert.Equal(1, probes.count);
                Assert.Single(probes.positions);
                Assert.Equal(new Vector3(0f, 1f, 2f), probes.positions[0]);
                var baked = probes.bakedProbes;
                Assert.Single(baked);
                Assert.Equal(0.75f, baked[0][0, 0], 5);
                Assert.Equal(0.5f, baked[0][1, 0], 5);
                Assert.Equal(0.25f, baked[0][2, 0], 5);

                // Built-scene LightmapSettings (class 157) with inline m_Lightmaps + m_LightProbes.
                var go = new GameObject("BuiltRenderer");
                owned.Add(go);
                var mr = go.AddComponent<MeshRenderer>();
                mr.lightmapIndex = 0;

                var file = new LoadedFile();
                file.Objects[10] = mr;
                file.Objects[2800000] = builtTex;
                file.Objects[25800002] = probes;

                string lmYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!157 &15700001
LightmapSettings:
  m_LightmapsMode: 0
  m_Lightmaps:
  - m_Lightmap: {fileID: 2800000}
    m_DirLightmap: {fileID: 0}
    m_ShadowMask: {fileID: 0}
  m_LightProbes: {fileID: 25800002}
";
                var lmDocs = UnityYaml.Parse(lmYaml);
                BakedLighting.ReadBuiltScene(lmDocs[0].Body, file, scene: 42, setMode: true);

                Assert.Equal(2, LightmapSettings.lightmaps.Length);
                Assert.Same(builtTex, LightmapSettings.lightmaps[1].lightmapColor);
                Assert.Equal(1, mr.lightmapIndex);
                Assert.Same(probes, LightmapSettings.lightProbes);
            }
            finally
            {
                for (int i = owned.Count - 1; i >= 0; i--)
                    if (owned[i] != null) UnityEngine.Object.DestroyImmediate(owned[i]);
                LightmapSettings.Reset();
            }
        }

        [Fact]
        public void LightProbesReadSerializedWithoutBakedCoefficientsKeepsBakedProbesEmpty()
        {
            string realtimeOnlyYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!258 &25800003
LightProbes:
  m_Name: RealtimeOnlyProbes
  m_Data:
    m_Positions:
    - {x: 1, y: 2, z: 3}
    m_Tetrahedralization:
      m_Tetrahedra: []
      m_HullRays: []
  m_BakedCoefficients: []
";
            var docs = UnityYaml.Parse(realtimeOnlyYaml);
            var probes = (LightProbes)Activator.CreateInstance(typeof(LightProbes), nonPublic: true);
            try
            {
                probes.ReadSerialized(docs[0].Body, null);
                Assert.Equal(1, probes.count);
                Assert.Single(probes.positions);
                Assert.Empty(probes.bakedProbes);
            }
            finally
            {
                if (probes != null) UnityEngine.Object.DestroyImmediate(probes);
            }
        }

        [Fact]
        public void CorruptLightingDataReplyFallsBackGracefullyWithoutThrowing()
        {
            var prev = RenderSettings.s_ReadLightingDataForTests;
            LightmapSettings.Reset();
            try
            {
                RenderSettings.s_ReadLightingDataForTests = _ => throw new InvalidOperationException("corrupt binary lighting data");
                var badRef = new ObjectRef(112000000, "deadbeefdeadbeefdeadbeefdeadbeef", 2);
                var resolved = RenderSettings.ReadLightingData(badRef, file: null, firstScene: true, scene: 0);
                Assert.Equal(badRef, resolved);
                Assert.Empty(LightmapSettings.lightmaps);
            }
            finally
            {
                RenderSettings.s_ReadLightingDataForTests = prev;
                LightmapSettings.Reset();
            }
        }
    }
}
