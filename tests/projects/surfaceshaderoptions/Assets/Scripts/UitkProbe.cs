using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;

public class UitkProbe : MonoBehaviour
{
    public UIDocument document;
    public Texture2D picture;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    readonly StringBuilder m_Out = new StringBuilder();
    readonly List<UnityEngine.Object> m_Owned = new List<UnityEngine.Object>();

    T Own<T>(T obj) where T : UnityEngine.Object { m_Owned.Add(obj); return obj; }

    static readonly string[] Shaders =
    {
        "Probe/SurfPlain",
        "Probe/SurfNoFog",
        "Probe/SurfFullFwdShadows",
        "Probe/SurfNoDirLightmap",
        "Probe/SurfAlphaFade",
        "Probe/SurfAlphaFadeFullShadows",
        "Probe/SurfCombined",
        "Probe/SurfStandardAlphaFade",
        "Probe/SurfNoFwdAdd",
        "Probe/SurfAlphaTest",
        "Probe/SurfVertexMod",
        "Probe/SurfKeepAlpha",
        "Probe/SurfNoLightmap",
        "Probe/SurfNoDynLightmap",
        "Probe/SurfAlphaBlend",
        "Probe/SurfAddShadow",
        "Probe/SurfNoVertexLights",
        "Probe/SurfHalfAsView",
        "Probe/SurfInterpolateView",
        "Probe/SurfExcludeDeferred",
        "Probe/SurfNoShadow",
        "Probe/SurfNoShadowNoLightmap",
        "Probe/SurfNoShadowFullShadows",
        "Probe/SurfNoMeta",
        "Probe/SurfExcludeDeferredNoShadow",
        "Probe/SurfExcludePrepass",
        "Probe/SurfNoLppv",
        "Probe/SurfNoAmbient",
        "Probe/SurfNoInstancing",
        "Probe/SurfNoShadowMask",
        "Probe/SurfNoShadowMaskFullShadows",
        "Probe/SurfNoShadowMaskExcludeDeferred",
        "Probe/SurfCustomModel",
        "Probe/FwdbaseNoDirLightmap",
        "Probe/FwdbaseFullShadows",
        "Probe/FwdbaseNoLightmap",
        "Probe/FwdbaseNoShadowMask",
        "Probe/PrepassNoDirLightmap",
        "Probe/PrepassNoShadowMask",
    };

    IEnumerator Start()
    {
        var outDir = Environment.GetEnvironmentVariable("SURFACE_SHADER_OPTIONS_OUT");
        if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(Application.temporaryCachePath, "surfaceshaderoptions");
        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, "values.jsonl");

        bool finished = false;
        bool savedFog = RenderSettings.fog;
        FogMode savedFogMode = RenderSettings.fogMode;
        Color savedFogColor = RenderSettings.fogColor;
        float savedFogStart = RenderSettings.fogStartDistance;
        float savedFogEnd = RenderSettings.fogEndDistance;
        AmbientMode savedAmbientMode = RenderSettings.ambientMode;
        Color savedAmbientLight = RenderSettings.ambientLight;

        try
        {
            foreach (var name in Shaders)
                RecordShaderMetadata(name);

            RecordRenderControls();

            m_Out.Append("{\"k\":\"complete\",\"v\":true}\n");
            finished = true;
        }
        finally
        {
            RenderSettings.fog = savedFog;
            RenderSettings.fogMode = savedFogMode;
            RenderSettings.fogColor = savedFogColor;
            RenderSettings.fogStartDistance = savedFogStart;
            RenderSettings.fogEndDistance = savedFogEnd;
            RenderSettings.ambientMode = savedAmbientMode;
            RenderSettings.ambientLight = savedAmbientLight;
            foreach (var o in m_Owned) { if (o != null) DestroyImmediate(o); }
            if (!finished) RecordStr("aborted", "true");
            File.WriteAllText(outPath, m_Out.ToString(), new UTF8Encoding(false));
#if UNITY_EDITOR
            UnityEditor.EditorApplication.Exit(0);
#else
            Application.Quit(0);
#endif
        }
        yield break;
    }

    void RecordShaderMetadata(string shaderName)
    {
        var key = shaderName.Replace('/', '.');
        var shader = Shader.Find(shaderName);
        RecordBool($"{key}.found", shader != null);
        if (shader == null) return;

        RecordInt($"{key}.subshaderCount", shader.subshaderCount);
        RecordInt($"{key}.passCount", shader.passCount);

        var mat = Own(new Material(shader));
        var passNames = new List<string>();
        var lightModes = new List<string>();
        for (int i = 0; i < shader.passCount; i++)
        {
            passNames.Add(mat.GetPassName(i));
            var tag = shader.FindPassTagValue(0, i, new ShaderTagId("LightMode"));
            lightModes.Add(string.IsNullOrEmpty(tag.name) ? "-" : tag.name);
        }
        RecordStr($"{key}.passNames", string.Join(",", passNames));
        RecordStr($"{key}.passLightModes", string.Join(",", lightModes));

        var space = shader.keywordSpace;
        var names = space.keywordNames;
        RecordInt($"{key}.keywordCount", (int)space.keywordCount);
        RecordStr($"{key}.keywordNames", string.Join(",", names));

        var flags = new List<string>();
        foreach (var kw in space.keywords)
            flags.Add($"{kw.name}:{(kw.isOverridable ? "G" : "L")}:{(kw.isDynamic ? "D" : "S")}");
        RecordStr($"{key}.keywordFlags", string.Join(",", flags));
    }

    void RecordRenderControls()
    {
        var rt = Own(new RenderTexture(32, 32, 24, RenderTextureFormat.ARGB32));
        rt.Create();
        var cpu = Own(new Texture2D(32, 32, TextureFormat.RGBA32, false));

        var camGo = Own(new GameObject("ProbeCam"));
        camGo.transform.position = Vector3.zero;
        camGo.transform.rotation = Quaternion.identity;
        var cam = camGo.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0f, 0f, 1f, 1f);
        cam.orthographic = false;
        cam.fieldOfView = 60f;
        cam.nearClipPlane = 0.1f;
        cam.farClipPlane = 50f;
        cam.targetTexture = rt;
        cam.allowHDR = false;
        cam.allowMSAA = false;

        var lightGo = Own(new GameObject("ProbeDirLight"));
        lightGo.transform.rotation = Quaternion.identity; // points +Z onto quad facing -Z
        var dirLight = lightGo.AddComponent<Light>();
        dirLight.type = LightType.Directional;
        dirLight.color = Color.white;
        dirLight.intensity = 1f;
        dirLight.shadows = LightShadows.None;

        var quad = Own(GameObject.CreatePrimitive(PrimitiveType.Quad));
        quad.transform.position = new Vector3(0f, 0f, 5f);
        quad.transform.rotation = Quaternion.identity;
        quad.transform.localScale = new Vector3(20f, 20f, 1f);
        var mr = quad.GetComponent<MeshRenderer>();

        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = Color.black;

        Color Sample(string shaderName, Color color)
        {
            var sh = Shader.Find(shaderName);
            var m = Own(new Material(sh));
            m.SetColor("_Color", color);
            mr.sharedMaterial = m;
            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            cpu.ReadPixels(new Rect(0, 0, 32, 32), 0, 0);
            cpu.Apply();
            RenderTexture.active = prev;
            return cpu.GetPixel(16, 16);
        }

        // 1. Fog control: bright green linear fog saturates at z=2, quad is at z=5.
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogStartDistance = 0f;
        RenderSettings.fogEndDistance = 2f;
        RenderSettings.fogColor = new Color(0f, 1f, 0f, 1f);

        RecordColor("render.fog.plain", Sample("Probe/SurfPlain", new Color(1f, 0f, 0f, 1f)));
        RecordColor("render.fog.nofog", Sample("Probe/SurfNoFog", new Color(1f, 0f, 0f, 1f)));

        // 2. Alpha:fade control: fog off, 50% alpha red over blue background.
        RenderSettings.fog = false;
        RecordColor("render.alpha.plain", Sample("Probe/SurfPlain", new Color(1f, 0f, 0f, 0.5f)));
        RecordColor("render.alpha.alphafade", Sample("Probe/SurfAlphaFade", new Color(1f, 0f, 0f, 0.5f)));
        RecordColor("render.alpha.standard_alphafade", Sample("Probe/SurfStandardAlphaFade", new Color(1f, 0f, 0f, 0.5f)));

        // 3. nodirlightmap & fullforwardshadows rendering sanity controls.
        RecordColor("render.nodirlightmap", Sample("Probe/SurfNoDirLightmap", new Color(1f, 1f, 1f, 1f)));
        RecordColor("render.fullforwardshadows", Sample("Probe/SurfFullFwdShadows", new Color(1f, 1f, 1f, 1f)));

        // 4. Combined all-4 control: fog ON (green), 50% alpha red over blue background -> unfogged + alpha-blended.
        RenderSettings.fog = true;
        RecordColor("render.combined", Sample("Probe/SurfCombined", new Color(1f, 0f, 0f, 0.5f)));

        // 5. alphatest:_Cutoff control: fog off, below cutoff discards to blue background, above renders red.
        RenderSettings.fog = false;
        RecordColor("render.alphatest.discard", Sample("Probe/SurfAlphaTest", new Color(1f, 0f, 0f, 0.25f)));
        RecordColor("render.alphatest.keep", Sample("Probe/SurfAlphaTest", new Color(1f, 0f, 0f, 0.75f)));

        // 6. vertex:vert modifier control: custom Input.vTint = (0, 1, 0) turns white albedo green.
        RecordColor("render.vertexmod", Sample("Probe/SurfVertexMod", new Color(1f, 1f, 1f, 1f)));

        // 7. keepalpha control: opaque SurfPlain outputs a=1, SurfKeepAlpha preserves a=0.5.
        RecordColorRgba("render.keepalpha.plain", Sample("Probe/SurfPlain", new Color(1f, 0f, 0f, 0.5f)));
        RecordColorRgba("render.keepalpha.keep", Sample("Probe/SurfKeepAlpha", new Color(1f, 0f, 0f, 0.5f)));

        // 8. alpha:blend control: 50% alpha red over blue background.
        RecordColor("render.alphablend", Sample("Probe/SurfAlphaBlend", new Color(1f, 0f, 0f, 0.5f)));

        // 9. nolightmap & noshadowmask rendering sanity controls.
        RecordColor("render.nolightmap", Sample("Probe/SurfNoLightmap", new Color(1f, 1f, 1f, 1f)));
        RecordColor("render.noshadowmask", Sample("Probe/SurfNoShadowMask", new Color(1f, 1f, 1f, 1f)));
    }

    void RecordColor(string prefix, Color c)
    {
        RecordNum($"{prefix}.r", c.r);
        RecordNum($"{prefix}.g", c.g);
        RecordNum($"{prefix}.b", c.b);
    }

    void RecordColorRgba(string prefix, Color c)
    {
        RecordNum($"{prefix}.r", c.r);
        RecordNum($"{prefix}.g", c.g);
        RecordNum($"{prefix}.b", c.b);
        RecordNum($"{prefix}.a", c.a);
    }

    void RecordStr(string k, string v) =>
        m_Out.Append("{\"k\":").Append(JsonStr(k)).Append(",\"v\":").Append(JsonStr(v)).Append("}\n");

    void RecordInt(string k, int v) =>
        m_Out.Append("{\"k\":").Append(JsonStr(k)).Append(",\"v\":").Append(v.ToString(Inv)).Append("}\n");

    void RecordBool(string k, bool v) =>
        m_Out.Append("{\"k\":").Append(JsonStr(k)).Append(",\"v\":").Append(v ? "true" : "false").Append("}\n");

    void RecordNum(string k, float v) =>
        m_Out.Append("{\"k\":").Append(JsonStr(k)).Append(",\"v\":").Append(v.ToString("F4", Inv)).Append("}\n");

    static string JsonStr(string s) =>
        "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"";
}
