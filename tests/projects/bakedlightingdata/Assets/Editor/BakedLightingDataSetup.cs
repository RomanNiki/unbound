using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>Authors and bakes the <c>bakedlightingdata</c> probe scenes in Unity 6000.0.71f1
/// (<c>Baked</c>, <c>UnbakedControl</c>, <c>InlineOverrideControl</c>) and runs Play-mode
/// reference captures.</summary>
public static class BakedLightingDataSetup
{
    public static void Create()
    {
        Directory.CreateDirectory("Assets/Scenes");
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        // Procedural warm skybox so m_BakedAmbientProbeInLinear is strongly non-zero and distinct.
        var skyMat = new Material(Shader.Find("Skybox/Procedural"));
        skyMat.SetFloat("_SunSize", 0.04f);
        skyMat.SetFloat("_AtmosphereThickness", 1.2f);
        skyMat.SetColor("_SkyTint", new Color(0.95f, 0.55f, 0.25f, 1f));
        skyMat.SetColor("_GroundColor", new Color(0.35f, 0.22f, 0.14f, 1f));
        skyMat.SetFloat("_Exposure", 1.4f);
        AssetDatabase.CreateAsset(skyMat, "Assets/Scenes/WarmSky.mat");

        var standard = Shader.Find("Standard");
        Material Mat(string name, Color color, float metallic = 0f, float glossiness = 0.2f)
        {
            var m = new Material(standard) { color = color };
            m.SetFloat("_Metallic", metallic);
            m.SetFloat("_Glossiness", glossiness);
            AssetDatabase.CreateAsset(m, $"Assets/Scenes/{name}.mat");
            return m;
        }

        var groundMat = Mat("Ground", new Color(0.72f, 0.72f, 0.72f));
        var blockMat = Mat("StaticBlock", new Color(0.85f, 0.85f, 0.85f));
        var sphereMat = Mat("DynamicSphere", Color.white);
        var mirrorMat = Mat("MirrorSphere", Color.white, metallic: 1f, glossiness: 0.95f);

        // Create static cube prefab (ContributeGI) to test both plain and stripped PrefabInstances.
        var proto = GameObject.CreatePrimitive(PrimitiveType.Cube);
        proto.name = "StaticBlock";
        proto.GetComponent<MeshRenderer>().sharedMaterial = blockMat;
        GameObjectUtility.SetStaticEditorFlags(proto, StaticEditorFlags.ContributeGI | StaticEditorFlags.BatchingStatic);
        var prefab = PrefabUtility.SaveAsPrefabAsset(proto, "Assets/Scenes/StaticBlock.prefab");
        Object.DestroyImmediate(proto);

        // Camera (SolidColor background keeps pixel comparison focused on lit surfaces while
        // RenderSettings.skybox drives the baked ambient probe).
        var camera = new GameObject("Main Camera", typeof(Camera));
        camera.tag = "MainCamera";
        camera.transform.position = new Vector3(0f, 2.2f, -5.8f);
        camera.transform.rotation = Quaternion.Euler(16f, 0f, 0f);
        var cam = camera.GetComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.08f, 0.1f, 0.14f, 1f);

        // Baked directional sun + left warm orange point light + right cool cyan point light.
        var sun = new GameObject("Sun Light", typeof(Light)).GetComponent<Light>();
        sun.transform.rotation = Quaternion.Euler(48f, -32f, 0f);
        sun.type = LightType.Directional;
        sun.color = new Color(1f, 0.92f, 0.82f);
        sun.intensity = 1.0f;
        sun.shadows = LightShadows.Hard;
        sun.lightmapBakeType = LightmapBakeType.Baked;

        var warmPoint = new GameObject("Warm Point Light", typeof(Light)).GetComponent<Light>();
        warmPoint.transform.position = new Vector3(-1.8f, 1.3f, -0.7f);
        warmPoint.type = LightType.Point;
        warmPoint.color = new Color(1f, 0.25f, 0.1f);
        warmPoint.intensity = 4.0f;
        warmPoint.range = 4.5f;
        warmPoint.shadows = LightShadows.Hard;
        warmPoint.lightmapBakeType = LightmapBakeType.Baked;

        var coolPoint = new GameObject("Cool Point Light", typeof(Light)).GetComponent<Light>();
        coolPoint.transform.position = new Vector3(1.8f, 1.3f, -0.7f);
        coolPoint.type = LightType.Point;
        coolPoint.color = new Color(0.1f, 0.65f, 1f);
        coolPoint.intensity = 4.0f;
        coolPoint.range = 4.5f;
        coolPoint.shadows = LightShadows.Hard;
        coolPoint.lightmapBakeType = LightmapBakeType.Baked;

        // Direct static ground plane.
        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.name = "Ground";
        ground.transform.position = Vector3.zero;
        ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
        GameObjectUtility.SetStaticEditorFlags(ground, StaticEditorFlags.ContributeGI | StaticEditorFlags.BatchingStatic);

        // Plain PrefabInstance static block (XOR fileID).
        var plainPrefab = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
        plainPrefab.name = "PrefabCubePlain";
        plainPrefab.transform.position = new Vector3(-1.4f, 0.5f, 0.6f);

        // Stripped PrefabInstance static block: referenced by RendererHolder so Unity writes a
        // stripped MeshRenderer document with its own scene fileID.
        var strippedPrefab = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
        strippedPrefab.name = "PrefabCubeStripped";
        strippedPrefab.transform.position = new Vector3(1.4f, 0.5f, 0.6f);
        var holder = new GameObject("RendererHolder", typeof(RendererHolder)).GetComponent<RendererHolder>();
        holder.targetRenderer = strippedPrefab.GetComponent<MeshRenderer>();

        // Dynamic probe-lit sphere.
        var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        sphere.name = "Dynamic Sphere";
        sphere.transform.position = new Vector3(0f, 0.6f, -0.8f);
        sphere.transform.localScale = Vector3.one * 0.8f;
        sphere.GetComponent<MeshRenderer>().sharedMaterial = sphereMat;

        // Baked reflection probe + mirror sphere.
        var refl = new GameObject("Reflection Probe", typeof(ReflectionProbe)).GetComponent<ReflectionProbe>();
        refl.transform.position = new Vector3(0f, 1.0f, 0f);
        refl.mode = ReflectionProbeMode.Baked;
        refl.size = new Vector3(8f, 4f, 8f);
        refl.resolution = 64;
        refl.hdr = true;
        refl.clearFlags = ReflectionProbeClearFlags.SolidColor;
        refl.backgroundColor = new Color(0.25f, 0.55f, 0.85f, 1f);
        GameObjectUtility.SetStaticEditorFlags(refl.gameObject, StaticEditorFlags.ReflectionProbeStatic);

        var mirror = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        mirror.name = "Mirror Sphere";
        mirror.transform.position = new Vector3(0f, 0.45f, -1.9f);
        mirror.transform.localScale = Vector3.one * 0.65f;
        mirror.GetComponent<MeshRenderer>().sharedMaterial = mirrorMat;

        // 3x2x3 LightProbeGroup spanning the warm-left to cool-right light gradient.
        var probes = new GameObject("Light Probe Group", typeof(LightProbeGroup)).GetComponent<LightProbeGroup>();
        var posList = new List<Vector3>();
        for (int x = -2; x <= 2; x += 2)
            for (int y = 0; y <= 2; y += 2)
                for (int z = -2; z <= 2; z += 2)
                    posList.Add(new Vector3(x, y + 0.2f, z));
        probes.probePositions = posList.ToArray();

        RenderSettings.skybox = skyMat;
        RenderSettings.sun = sun;
        RenderSettings.ambientMode = AmbientMode.Skybox;
        RenderSettings.ambientIntensity = 1.0f;

        var settings = new LightingSettings
        {
            name = "ProbeLightingSettings",
            bakedGI = true,
            realtimeGI = false,
            lightmapper = LightingSettings.Lightmapper.ProgressiveCPU,
            lightmapResolution = 8f,
            lightmapPadding = 2,
            lightmapMaxSize = 256,
            directionalityMode = LightmapsMode.NonDirectional,
            lightmapCompression = LightmapCompression.None,
            ao = false,
            directSampleCount = 32,
            indirectSampleCount = 64,
            environmentSampleCount = 64,
            maxBounces = 2,
            filteringMode = LightingSettings.FilterMode.None,
            denoiserTypeDirect = LightingSettings.DenoiserType.None,
            denoiserTypeIndirect = LightingSettings.DenoiserType.None,
            denoiserTypeAO = LightingSettings.DenoiserType.None,
            mixedBakeMode = MixedLightingMode.IndirectOnly,
        };
        AssetDatabase.CreateAsset(settings, "Assets/Scenes/ProbeLightingSettings.lighting");
        Lightmapping.lightingSettings = settings;

        // Save UnbakedControl BEFORE baking with null LightingDataAsset (absent control).
        Lightmapping.lightingDataAsset = null;
        EditorSceneManager.SaveScene(scene, "Assets/Scenes/UnbakedControl.unity");

        // Save and bake Baked.unity (produces binary Assets/Scenes/Baked/LightingData.asset).
        EditorSceneManager.SaveScene(scene, "Assets/Scenes/Baked.unity");
        if (!Lightmapping.Bake())
            Debug.LogError("bakedlightingdata: Lightmapping.Bake() failed");
        EditorSceneManager.SaveScene(scene, "Assets/Scenes/Baked.unity");
        AssetDatabase.SaveAssets();

        // Create InlineOverrideControl.unity by copying Baked.unity (keeping m_LightingDataAsset)
        // and patching Ground's MeshRenderer inline m_LightmapIndex & m_LightmapTilingOffset to
        // sentinel values so we prove LightingDataAsset takes precedence.
        var bakedYaml = File.ReadAllText("Assets/Scenes/Baked.unity");
        var patched = PatchGroundInlineLightmap(bakedYaml);
        File.WriteAllText("Assets/Scenes/InlineOverrideControl.unity", patched);
        AssetDatabase.Refresh();

        EditorBuildSettings.scenes = new[]
        {
            new EditorBuildSettingsScene("Assets/Scenes/Baked.unity", true),
            new EditorBuildSettingsScene("Assets/Scenes/UnbakedControl.unity", true),
            new EditorBuildSettingsScene("Assets/Scenes/InlineOverrideControl.unity", true),
        };
        AssetDatabase.SaveAssets();
        EditorApplication.Exit(0);
    }

    static string PatchGroundInlineLightmap(string yaml)
    {
        // Find Ground GameObject fileID, then patch the MeshRenderer whose m_GameObject matches.
        var docs = Regex.Split(yaml, @"(?=^--- !u!)", RegexOptions.Multiline);
        string groundGoId = null;
        foreach (var d in docs)
        {
            if (d.StartsWith("--- !u!1 &") && d.Contains("\n  m_Name: Ground\n"))
            {
                var m = Regex.Match(d, @"^--- !u!1 &(\d+)");
                if (m.Success) groundGoId = m.Groups[1].Value;
            }
        }
        if (string.IsNullOrEmpty(groundGoId))
        {
            Debug.LogError("Could not find Ground GameObject in Baked.unity");
            return yaml;
        }
        bool patched = false;
        for (int i = 0; i < docs.Length; i++)
        {
            if (docs[i].StartsWith("--- !u!23 &") && docs[i].Contains($"m_GameObject: {{fileID: {groundGoId}}}"))
            {
                if (docs[i].Contains("m_LightmapIndex:"))
                    docs[i] = Regex.Replace(docs[i], @"m_LightmapIndex: \d+", "m_LightmapIndex: 7");
                else
                    docs[i] = docs[i].TrimEnd('\n') + "\n  m_LightmapIndex: 7\n";
                if (docs[i].Contains("m_LightmapTilingOffset:"))
                    docs[i] = Regex.Replace(docs[i], @"m_LightmapTilingOffset: \{[^\n]+\}",
                        "m_LightmapTilingOffset: {x: 0.123, y: 0.456, z: 0.789, w: 0.321}");
                else
                    docs[i] = docs[i].TrimEnd('\n') + "\n  m_LightmapTilingOffset: {x: 0.123, y: 0.456, z: 0.789, w: 0.321}\n";
                patched = true;
                break;
            }
        }
        if (!patched)
            Debug.LogError("Could not patch Ground MeshRenderer in InlineOverrideControl.unity");
        return string.Concat(docs);
    }

    public static void Record()
    {
        EditorSettings.asyncShaderCompilation = false;
        EditorSceneManager.OpenScene("Assets/Scenes/Baked.unity");
        EditorApplication.EnterPlaymode();
    }
}
