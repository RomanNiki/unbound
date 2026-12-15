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
        "Probe/FFDefault",
        "Probe/FFGlobal",
        "Probe/FFOff",
        "Probe/FFLinear",
        "Probe/FFExp",
        "Probe/FFExp2",
        "Probe/FFCategoryOff",
        "Probe/FFCategoryOffOverrideGlobal",
        "Probe/FFColorOnly",
        "Probe/FFLinearColor",
        "Probe/FFExpDensity",
        "Probe/FFLinearRange",
    };

    IEnumerator Start()
    {
        var outDir = Environment.GetEnvironmentVariable("FIXED_FUNCTION_FOG_OUT");
        if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(Application.temporaryCachePath, "fixedfunctionfog");
        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, "values.jsonl");

        bool finished = false;
        bool savedFog = RenderSettings.fog;
        FogMode savedFogMode = RenderSettings.fogMode;
        Color savedFogColor = RenderSettings.fogColor;
        float savedFogStart = RenderSettings.fogStartDistance;
        float savedFogEnd = RenderSettings.fogEndDistance;
        float savedFogDensity = RenderSettings.fogDensity;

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
            RenderSettings.fogDensity = savedFogDensity;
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

        var space = shader.keywordSpace;
        var names = space.keywordNames;
        RecordInt($"{key}.keywordCount", (int)space.keywordCount);
        RecordStr($"{key}.keywordNames", string.Join(",", names));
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
        cam.backgroundColor = new Color(0f, 0f, 0.5f, 1f);
        cam.orthographic = false;
        cam.fieldOfView = 60f;
        cam.nearClipPlane = 0.1f;
        cam.farClipPlane = 50f;
        cam.targetTexture = rt;
        cam.allowHDR = false;
        cam.allowMSAA = false;

        var quad = Own(GameObject.CreatePrimitive(PrimitiveType.Quad));
        quad.transform.position = new Vector3(0f, 0f, 5f);
        quad.transform.localScale = new Vector3(2f, 2f, 1f);
        var mr = quad.GetComponent<MeshRenderer>();

        void Capture(string label, string shaderName)
        {
            var sh = Shader.Find(shaderName);
            if (sh == null) { RecordStr($"render.{label}", "missing"); return; }
            var mat = Own(new Material(sh));
            mr.sharedMaterial = mat;
            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            cpu.ReadPixels(new Rect(0, 0, 32, 32), 0, 0);
            cpu.Apply();
            RenderTexture.active = prev;
            var px = cpu.GetPixel(16, 16);
            RecordFloat($"render.{label}.r", px.r);
            RecordFloat($"render.{label}.g", px.g);
            RecordFloat($"render.{label}.b", px.b);
        }

        // Case 1: Global Linear fog ON (start=2, end=10, z=6 => factor 0.5, green fog over white quad)
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0f, 1f, 0f, 1f);
        RenderSettings.fogStartDistance = 2f;
        RenderSettings.fogEndDistance = 10f;
        RenderSettings.fogDensity = 0.25f;

        Capture("linearFogOn.default", "Probe/FFDefault");
        Capture("linearFogOn.global", "Probe/FFGlobal");
        Capture("linearFogOn.off", "Probe/FFOff");
        Capture("linearFogOn.catOff", "Probe/FFCategoryOff");
        Capture("linearFogOn.catOffOverrideGlobal", "Probe/FFCategoryOffOverrideGlobal");
        Capture("linearFogOn.linear", "Probe/FFLinear");
        Capture("linearFogOn.exp", "Probe/FFExp");
        Capture("linearFogOn.exp2", "Probe/FFExp2");
        Capture("linearFogOn.colorOnly", "Probe/FFColorOnly");
        Capture("linearFogOn.linearColor", "Probe/FFLinearColor");
        Capture("linearFogOn.expDensity", "Probe/FFExpDensity");
        Capture("linearFogOn.linearRange", "Probe/FFLinearRange");

        // Case 2: Global fog OFF (control: Global/Off have no fog; check whether explicit Linear/Exp/Exp2 still fog)
        RenderSettings.fog = false;
        RenderSettings.fogColor = new Color(0f, 1f, 0f, 1f);
        RenderSettings.fogStartDistance = 2f;
        RenderSettings.fogEndDistance = 10f;
        RenderSettings.fogDensity = 0.25f;

        Capture("fogOff.default", "Probe/FFDefault");
        Capture("fogOff.off", "Probe/FFOff");
        Capture("fogOff.linear", "Probe/FFLinear");
        Capture("fogOff.exp", "Probe/FFExp");
        Capture("fogOff.exp2", "Probe/FFExp2");
    }

    void RecordBool(string k, bool v) => m_Out.Append("{\"k\":\"").Append(k).Append("\",\"v\":").Append(v ? "true" : "false").Append("}\n");
    void RecordInt(string k, int v) => m_Out.Append("{\"k\":\"").Append(k).Append("\",\"v\":").Append(v.ToString(Inv)).Append("}\n");
    void RecordFloat(string k, float v) => m_Out.Append("{\"k\":\"").Append(k).Append("\",\"v\":").Append(v.ToString("R", Inv)).Append("}\n");
    void RecordStr(string k, string v) => m_Out.Append("{\"k\":\"").Append(k).Append("\",\"v\":\"").Append(v.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\"}\n");
}
