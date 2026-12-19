using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

/// <summary>
/// Measures automatic default skybox reflection cubemap and ambient probe behaviour in standalone
/// scenes without a LightingDataAsset (legacy v12 + LightingSettings, v12 mismatch, legacy v11,
/// Unity 6 m_BakeOnSceneLoad) alongside controls (ManualNoData, CustomOverride, ExplicitData) in
/// both Gamma and Linear colour spaces.
/// </summary>
public class AutoDefaultReflectionProbe : MonoBehaviour
{
    const int Width = 256, Height = 144;
    const int SphereLayer = 8;
    static readonly string[] Scenes =
    {
        "LegacyAutoV12",
        "LegacyAutoV12Mismatch",
        "LegacyAutoV11NoAsset",
        "BakeOnSceneLoad",
        "ManualNoData",
        "CustomOverride",
        "ExplicitData",
    };

    readonly StringBuilder m_Out = new StringBuilder();
    Material m_StandardTemplate;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (FindAnyObjectByType<AutoDefaultReflectionProbe>() != null) return;
        var go = new GameObject("AutoDefaultReflectionProbe");
        DontDestroyOnLoad(go);
        go.AddComponent<AutoDefaultReflectionProbe>();
    }

    static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);

    IEnumerator Start()
    {
        var dir = Environment.GetEnvironmentVariable("AUTO_DEFAULT_REFLECTION_OUT");
        if (string.IsNullOrEmpty(dir))
            dir = Path.Combine(Application.persistentDataPath, "autodefaultreflection");
        Directory.CreateDirectory(dir);
        m_StandardTemplate = Resources.Load<Material>("ProbeStandard");
        string cs = QualitySettings.activeColorSpace.ToString();

        string singleScene = Environment.GetEnvironmentVariable("AUTO_DEFAULT_REFLECTION_SINGLE_SCENE");
        string[] scenesToRun = string.IsNullOrEmpty(singleScene) ? Scenes : new[] { singleScene };

        foreach (var scene in scenesToRun)
        {
            if (SceneManager.GetActiveScene().name != scene)
            {
                SceneManager.LoadScene(scene);
                yield return null;
            }
            BuildSpheres();
            for (int i = 0; i < 3; i++) yield return null;
            RecordScene(dir, cs, scene);

            if (scene == "ExplicitData")
            {
                // Runtime control: switching to Custom with null customReflectionTexture must return
                // UnityBlackCube instead of falling back to the scene's baked reflection.
                var prevMode = RenderSettings.defaultReflectionMode;
                var prevCustom = RenderSettings.customReflectionTexture;
                RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
                RenderSettings.customReflectionTexture = null;
                yield return null;
                var tex = ReflectionProbe.defaultTexture;
                bool isBlack = tex == null || tex.name == "UnityBlackCube";
                m_Out.Append($"{{\"colorSpace\":\"{cs}\",\"scene\":\"ExplicitDataCustomNull\",\"isBlack\":{(isBlack ? "true" : "false")},\"size\":{(tex ? tex.width : 0)}}}\n");
                RenderSettings.customReflectionTexture = prevCustom;
                RenderSettings.defaultReflectionMode = prevMode;
            }
        }

        string outFile = Path.Combine(dir, $"{cs}.jsonl");
        if (string.IsNullOrEmpty(singleScene))
            File.WriteAllText(outFile, m_Out.ToString());
        else
            File.AppendAllText(outFile, m_Out.ToString());
#if UNITY_EDITOR
        UnityEditor.EditorApplication.Exit(0);
#else
        Application.Quit();
#endif
    }

    void BuildSpheres()
    {
        var shader = m_StandardTemplate != null ? m_StandardTemplate.shader : Shader.Find("Standard");
        MakeSphere(0, shader, 1f, 0.95f);
        MakeSphere(1, shader, 1f, 0.50f);
        MakeSphere(2, shader, 1f, 0.00f);
        MakeSphere(3, shader, 0f, 0.95f);
    }

    void MakeSphere(int index, Shader shader, float metallic, float smoothness)
    {
        var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        sphere.layer = SphereLayer;
        sphere.transform.position = new Vector3(-3.3f + 2.2f * index, 0.8f, 0f);
        sphere.transform.localScale = Vector3.one * 1.6f;
        var mat = m_StandardTemplate != null ? new Material(m_StandardTemplate) : new Material(shader);
        mat.color = new Color(0.9f, 0.9f, 0.9f, 1f);
        mat.SetFloat("_Metallic", metallic);
        mat.SetFloat("_Glossiness", smoothness);
        sphere.GetComponent<Renderer>().sharedMaterial = mat;
    }

    void RecordScene(string dir, string cs, string scene)
    {
        var reflection = ReflectionProbe.defaultTexture;
        bool isBlack = reflection == null || reflection.name == "UnityBlackCube";
        var decode = ReflectionProbe.defaultTextureHDRDecodeValues;
        var probe = RenderSettings.ambientProbe;

        var go = new GameObject("ProbeCamera");
        go.transform.position = new Vector3(0f, 1.4f, -6.5f);
        go.transform.LookAt(new Vector3(0f, 0.8f, 0f));
        var camera = go.AddComponent<Camera>();
        camera.cullingMask = 1 << SphereLayer;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(0.25f, 0.30f, 0.40f, 1f);
        camera.allowHDR = false;
        var target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32);
        camera.targetTexture = target;
        camera.Render();
        RenderTexture.active = target;
        var image = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
        image.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
        image.Apply();
        RenderTexture.active = null;
        camera.targetTexture = null;

        File.WriteAllBytes(Path.Combine(dir, $"{cs}_{scene}.png"), image.EncodeToPNG());

        m_Out.Append($"{{\"colorSpace\":\"{cs}\",\"scene\":\"{scene}\",\"isBlack\":{(isBlack ? "true" : "false")},")
            .Append($"\"size\":{(reflection ? reflection.width : 0)},")
            .Append($"\"decode\":[{F(decode.x)},{F(decode.y)},{F(decode.z)},{F(decode.w)}],")
            .Append($"\"ambient\":[{F(probe[0, 0])},{F(probe[1, 0])},{F(probe[2, 0])}]}}\n");

        DestroyImmediate(target);
        DestroyImmediate(go);
        DestroyImmediate(image);
    }
}
