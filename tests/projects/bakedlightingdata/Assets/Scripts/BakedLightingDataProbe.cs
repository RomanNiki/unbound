using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

/// <summary>Runtime parity probe for binary <c>LightingDataAsset</c> (1120) and <c>LightProbes</c>
/// (258) loading across three scenes:
/// <list type="bullet">
/// <item><c>Baked</c>: baked skybox ambient probe, lightmaps, embedded <c>LightProbes</c>
/// interpolation across multiple tetrahedra, direct + plain-prefab + stripped-prefab renderer
/// bindings, light baking outputs, reflection probe baked cubemap, and rendered frames.</item>
/// <item><c>UnbakedControl</c>: identical scene without <c>LightingDataAsset</c> (control proving
/// <c>LightingDataAsset</c> changes <c>RenderSettings.ambientProbe</c>, lightmaps, light probes,
/// renderer lightmap bindings, and rendered pixels).</item>
/// <item><c>InlineOverrideControl</c>: baked scene with sentinel inline <c>m_LightmapIndex</c> /
/// <c>m_LightmapTilingOffset</c> on <c>Ground</c> (control proving <c>LightingDataAsset</c>
/// overrides inline scene values).</item>
/// </list></summary>
public class BakedLightingDataProbe : MonoBehaviour
{
    const int Width = 320, Height = 180;
    static bool s_Started;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (s_Started) return;
        s_Started = true;
        var go = new GameObject("BakedLightingDataProbe");
        DontDestroyOnLoad(go);
        go.AddComponent<BakedLightingDataProbe>();
    }

    static string F(float f) => f.ToString("R", CultureInfo.InvariantCulture);

    static string ShArray(SphericalHarmonicsL2 sh)
    {
        var parts = new string[27];
        for (int i = 0; i < 27; i++)
            parts[i] = F(sh[i / 9, i % 9]);
        return "[" + string.Join(",", parts) + "]";
    }

    static void Row(StringBuilder sb, string key, string jsonValue) =>
        sb.Append($"{{\"key\":\"{key}\",\"value\":{jsonValue}}}\n");

    static void RowStr(StringBuilder sb, string key, string text) =>
        Row(sb, key, "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");

    static void CaptureFrame(string pngPath, bool headless)
    {
        if (headless || string.IsNullOrEmpty(pngPath)) return;
        var camera = Camera.main;
        if (camera == null) return;
        var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32);
        camera.targetTexture = rt;
        camera.Render();
        RenderTexture.active = rt;
        var tex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
        tex.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
        tex.Apply();
        RenderTexture.active = null;
        camera.targetTexture = null;
        File.WriteAllBytes(pngPath, tex.EncodeToPNG());
        Destroy(tex);
        rt.Release();
        Destroy(rt);
    }

    static void RecordSceneLighting(StringBuilder sb, string prefix)
    {
        Row(sb, $"{prefix}.ambientProbe", ShArray(RenderSettings.ambientProbe));
        Row(sb, $"{prefix}.ambientMode", ((int)RenderSettings.ambientMode).ToString(CultureInfo.InvariantCulture));
        Row(sb, $"{prefix}.lightmapsCount", LightmapSettings.lightmaps.Length.ToString(CultureInfo.InvariantCulture));
        RowStr(sb, $"{prefix}.lightmapsMode", LightmapSettings.lightmapsMode.ToString());
        for (int i = 0; i < LightmapSettings.lightmaps.Length; i++)
        {
            var m = LightmapSettings.lightmaps[i];
            var c = m.lightmapColor;
            RowStr(sb, $"{prefix}.lightmap.{i}",
                c != null ? $"{c.name} {c.width}x{c.height} {c.format} dir:{m.lightmapDir != null} mask:{m.shadowMask != null}" : "null");
        }

        var lp = LightmapSettings.lightProbes;
        Row(sb, $"{prefix}.probes.exists", lp != null ? "true" : "false");
        if (lp != null)
        {
            var positions = lp.positions;
            var baked = lp.bakedProbes;
            Row(sb, $"{prefix}.probes.count", lp.count.ToString(CultureInfo.InvariantCulture));
            Row(sb, $"{prefix}.probes.cellCount", lp.cellCount.ToString(CultureInfo.InvariantCulture));
            Row(sb, $"{prefix}.probes.positionsLength", positions.Length.ToString(CultureInfo.InvariantCulture));
            Row(sb, $"{prefix}.probes.bakedProbesLength", baked.Length.ToString(CultureInfo.InvariantCulture));
            if (positions.Length > 0)
            {
                var p0 = positions[0];
                var plast = positions[positions.Length - 1];
                Row(sb, $"{prefix}.probes.position.0", $"[{F(p0.x)},{F(p0.y)},{F(p0.z)}]");
                Row(sb, $"{prefix}.probes.position.last", $"[{F(plast.x)},{F(plast.y)},{F(plast.z)}]");
            }
            if (baked.Length > 0)
            {
                Row(sb, $"{prefix}.probes.baked.0", ShArray(baked[0]));
                Row(sb, $"{prefix}.probes.baked.last", ShArray(baked[baked.Length - 1]));
            }
        }

        foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None)
            .OrderBy(x => x.name, StringComparer.Ordinal)
            .ThenBy(x => x.transform.position.x))
        {
            var st = r.lightmapScaleOffset;
            Row(sb, $"{prefix}.renderer.{r.name}",
                $"[{r.lightmapIndex},{F(st.x)},{F(st.y)},{F(st.z)},{F(st.w)}]");
        }

        var holder = FindFirstObjectByType<RendererHolder>();
        if (holder != null && holder.targetRenderer != null)
        {
            var st = holder.targetRenderer.lightmapScaleOffset;
            Row(sb, $"{prefix}.holderTarget",
                $"[{holder.targetRenderer.lightmapIndex},{F(st.x)},{F(st.y)},{F(st.z)},{F(st.w)}]");
        }

        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)
            .OrderBy(x => x.name, StringComparer.Ordinal))
        {
            var o = l.bakingOutput;
            RowStr(sb, $"{prefix}.light.{l.name}",
                $"{o.probeOcclusionLightIndex} {o.occlusionMaskChannel} {o.lightmapBakeType} {o.mixedLightingMode} {o.isBaked}");
        }

        foreach (var rp in FindObjectsByType<ReflectionProbe>(FindObjectsSortMode.None)
            .OrderBy(x => x.name, StringComparer.Ordinal))
        {
            var t = rp.bakedTexture;
            RowStr(sb, $"{prefix}.reflection.{rp.name}",
                t != null ? $"{t.GetType().Name} {t.width}x{t.height} {t.dimension}" : "null");
        }
    }

    IEnumerator Start()
    {
        var outDir = Environment.GetEnvironmentVariable("BAKED_LIGHTING_DATA_OUT");
        bool headless = Environment.GetEnvironmentVariable("BAKED_LIGHTING_DATA_HEADLESS") == "1";
        if (string.IsNullOrEmpty(outDir))
            yield break;

        Directory.CreateDirectory(outDir);
        var sb = new StringBuilder();

        // --- Scene 0: Baked ---
        for (int i = 0; i < 3; i++) yield return null;
        RecordSceneLighting(sb, "baked");

        var sphere = GameObject.Find("Dynamic Sphere");
        var sphereRenderer = sphere != null ? sphere.GetComponent<MeshRenderer>() : null;
        var positions = new (string Label, Vector3 Pos)[]
        {
            ("left", new Vector3(-1.3f, 0.6f, -0.8f)),
            ("center", new Vector3(0.0f, 0.6f, -0.8f)),
            ("right", new Vector3(1.3f, 0.6f, -0.8f)),
        };
        foreach (var (label, pos) in positions)
        {
            if (sphere != null) sphere.transform.position = pos;
            yield return null;
            LightProbes.GetInterpolatedProbe(pos, sphereRenderer, out var sh);
            Row(sb, $"baked.interp.{label}", ShArray(sh));
            CaptureFrame(Path.Combine(outDir, $"baked_{label}.png"), headless);
        }

        // --- Scene 1: UnbakedControl (no LightingDataAsset) ---
        SceneManager.LoadScene("UnbakedControl", LoadSceneMode.Single);
        for (int i = 0; i < 3; i++) yield return null;
        RecordSceneLighting(sb, "unbaked");
        CaptureFrame(Path.Combine(outDir, "unbaked.png"), headless);

        // --- Scene 2: InlineOverrideControl (LightingDataAsset overrides inline m_LightmapTilingOffset) ---
        SceneManager.LoadScene("InlineOverrideControl", LoadSceneMode.Single);
        for (int i = 0; i < 3; i++) yield return null;
        var ground = GameObject.Find("Ground")?.GetComponent<MeshRenderer>();
        if (ground != null)
        {
            var st = ground.lightmapScaleOffset;
            Row(sb, "inline_ctrl.renderer.Ground",
                $"[{ground.lightmapIndex},{F(st.x)},{F(st.y)},{F(st.z)},{F(st.w)}]");
        }
        Row(sb, "inline_ctrl.ambientProbe", ShArray(RenderSettings.ambientProbe));

        RowStr(sb, "complete", "1");
        File.WriteAllText(Path.Combine(outDir, "values.jsonl"), sb.ToString());
        Debug.Log("bakedlightingdata probe written to " + outDir);

#if UNITY_EDITOR
        UnityEditor.EditorApplication.Exit(0);
#else
        Application.Quit();
#endif
    }
}
