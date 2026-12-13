using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>Verifies Skybox/6 Sided face placement, UV orientation, _Rotation, _Tint, _Exposure,
/// far-plane depth ordering, orthographic projection, SRP DrawSkybox / CreateSkyboxRendererList,
/// DynamicGI.UpdateEnvironment ambient SH, and Camera.RenderToCubemap against the Unity 6000.0.71f1
/// Editor.</summary>
public sealed class Skybox6SidedProbe : MonoBehaviour
{
    const int Size = 64;
    readonly StringBuilder m_Out = new StringBuilder();
    Camera m_Camera;
    RenderTexture m_Target;
    Texture2D m_Read;
    Material m_Sky;
    Texture2D[] m_Faces;

    static readonly string[] s_FaceProps =
    {
        "_FrontTex", "_BackTex", "_LeftTex", "_RightTex", "_UpTex", "_DownTex"
    };

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot() => new GameObject("Skybox6SidedProbe").AddComponent<Skybox6SidedProbe>();

    static string F(float f) => f.ToString("R", CultureInfo.InvariantCulture);

    void RecFloats(string key, params float[] values) =>
        m_Out.Append("{\"k\":\"").Append(key).Append("\",\"v\":[").Append(string.Join(",", values.Select(F))).Append("]}\n");

    /// <summary>Creates a 64x64 texture encoding face identity in R and exact (u, v) in (G, B),
    /// with an asymmetric corner highlight so flips or rotations cannot hide.</summary>
    static Texture2D MakeFaceTexture(int faceIndex)
    {
        var tex = new Texture2D(Size, Size, TextureFormat.RGBA32, false, false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            anisoLevel = 0,
        };
        float faceR = 0.10f + faceIndex * 0.15f;
        var pixels = new Color[Size * Size];
        for (int y = 0; y < Size; y++)
        {
            float v = (y + 0.5f) / Size;
            for (int x = 0; x < Size; x++)
            {
                float u = (x + 0.5f) / Size;
                pixels[y * Size + x] = new Color(faceR, u, v, 1f);
            }
        }
        tex.SetPixels(pixels);
        tex.Apply(false, false);
        return tex;
    }

    void RenderAndSample(string prefix, Quaternion rotation)
    {
        m_Camera.transform.SetPositionAndRotation(Vector3.zero, rotation);
        m_Camera.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = m_Target;
        m_Read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0, false);
        m_Read.Apply(false, false);
        RenderTexture.active = prev;

        Sample(prefix + ".center", 32, 32);
        Sample(prefix + ".tl", 12, 52);
        Sample(prefix + ".tr", 52, 52);
        Sample(prefix + ".bl", 12, 12);
        Sample(prefix + ".br", 52, 12);
    }

    void Sample(string key, int x, int y)
    {
        Color c = m_Read.GetPixel(x, y);
        RecFloats(key, c.r, c.g, c.b);
    }

    sealed class MinimalSkyPipelineAsset : RenderPipelineAsset<MinimalSkyPipeline>
    {
        public bool UseRendererList;
        public bool UseCustomMatrices;
        public Matrix4x4 CustomProjection;
        public Matrix4x4 CustomView;
        protected override RenderPipeline CreatePipeline() => new MinimalSkyPipeline(this);
    }

    sealed class MinimalSkyPipeline : RenderPipeline
    {
        readonly MinimalSkyPipelineAsset m_Asset;
        public MinimalSkyPipeline(MinimalSkyPipelineAsset asset) => m_Asset = asset;

        protected override void Render(ScriptableRenderContext context, Camera[] cameras) { }

        protected override void Render(ScriptableRenderContext context, List<Camera> cameras)
        {
            for (int i = 0; i < cameras.Count; i++)
            {
                var cam = cameras[i];
                context.SetupCameraProperties(cam);
                var cmd = new CommandBuffer { name = "SkyProbe" };
                cmd.SetRenderTarget(cam.targetTexture);
                cmd.ClearRenderTarget(true, true, Color.black);
                context.ExecuteCommandBuffer(cmd);
                cmd.Clear();
                if (m_Asset.UseRendererList)
                {
                    var list = m_Asset.UseCustomMatrices
                        ? context.CreateSkyboxRendererList(cam, m_Asset.CustomProjection, m_Asset.CustomView)
                        : context.CreateSkyboxRendererList(cam);
                    cmd.DrawRendererList(list);
                    context.ExecuteCommandBuffer(cmd);
                }
                else
                {
#pragma warning disable CS0618
                    context.DrawSkybox(cam);
#pragma warning restore CS0618
                }
                cmd.Release();
                context.Submit();
            }
        }
    }

    IEnumerator Start()
    {
        yield return null;

        var camGo = new GameObject("ProbeCamera");
        m_Camera = camGo.AddComponent<Camera>();
        m_Camera.enabled = false;
        m_Camera.clearFlags = CameraClearFlags.Skybox;
        m_Camera.backgroundColor = Color.black;
        m_Camera.cullingMask = 0;
        m_Camera.fieldOfView = 90f;
        m_Camera.aspect = 1f;
        m_Camera.nearClipPlane = 0.3f;
        m_Camera.farClipPlane = 100f;
        m_Camera.allowHDR = false;
        m_Camera.allowMSAA = false;

        m_Target = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        m_Target.Create();
        m_Camera.targetTexture = m_Target;
        m_Read = new Texture2D(Size, Size, TextureFormat.RGBA32, false, false);

        var shader = Shader.Find("Skybox/6 Sided");
        m_Sky = new Material(shader) { name = "SixSidedProbe" };
        m_Sky.SetColor("_Tint", new Color(0.5f, 0.5f, 0.5f, 0.5f));
        m_Sky.SetFloat("_Exposure", 1f);
        m_Sky.SetFloat("_Rotation", 0f);
        m_Faces = new Texture2D[6];
        for (int i = 0; i < 6; i++)
        {
            m_Faces[i] = MakeFaceTexture(i);
            m_Sky.SetTexture(s_FaceProps[i], m_Faces[i]);
        }

        var prevSky = RenderSettings.skybox;
        var prevAmbientMode = RenderSettings.ambientMode;
        var prevAmbientIntensity = RenderSettings.ambientIntensity;
        RenderSettings.skybox = m_Sky;
        RenderSettings.ambientMode = AmbientMode.Skybox;
        RenderSettings.ambientIntensity = 1f;

        // 1. All 6 cardinal faces at _Rotation = 0.
        RenderAndSample("rot0.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));
        RenderAndSample("rot0.negZ", Quaternion.LookRotation(Vector3.back, Vector3.up));
        RenderAndSample("rot0.posX", Quaternion.LookRotation(Vector3.right, Vector3.up));
        RenderAndSample("rot0.negX", Quaternion.LookRotation(Vector3.left, Vector3.up));
        RenderAndSample("rot0.posY", Quaternion.LookRotation(Vector3.up, Vector3.back));
        RenderAndSample("rot0.negY", Quaternion.LookRotation(Vector3.down, Vector3.forward));

        // 2. _Rotation = 45 (seam & rotation sign) and _Rotation = 90 (face wrap).
        m_Sky.SetFloat("_Rotation", 45f);
        RenderAndSample("rot45.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));
        RenderAndSample("rot45.yaw45", Quaternion.Euler(0f, 45f, 0f));
        RenderAndSample("rot45.yawNeg45", Quaternion.Euler(0f, -45f, 0f));
        RenderAndSample("rot45.posY", Quaternion.LookRotation(Vector3.up, Vector3.back));

        m_Sky.SetFloat("_Rotation", 90f);
        RenderAndSample("rot90.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));
        RenderAndSample("rot90.posX", Quaternion.LookRotation(Vector3.right, Vector3.up));
        RenderAndSample("rot90.posY", Quaternion.LookRotation(Vector3.up, Vector3.back));

        // 3. _Tint & _Exposure control.
        m_Sky.SetFloat("_Rotation", 0f);
        m_Sky.SetColor("_Tint", new Color(0.8f, 0.5f, 0.3f, 1f));
        m_Sky.SetFloat("_Exposure", 1.5f);
        RenderAndSample("tinted.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));

        // Restore neutral tint/exposure.
        m_Sky.SetColor("_Tint", new Color(0.5f, 0.5f, 0.5f, 0.5f));
        m_Sky.SetFloat("_Exposure", 1f);

        // 4. Far-plane depth control: opaque quad at 0.85 * farClipPlane must NOT be occluded by skybox cube.
        var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        quad.layer = 30;
        quad.transform.position = new Vector3(0f, 0f, 85f);
        quad.transform.localScale = new Vector3(40f, 40f, 1f);
        var quadMat = new Material(Shader.Find("Unlit/Color"));
        quadMat.color = new Color(1f, 0f, 1f, 1f);
        quad.GetComponent<Renderer>().sharedMaterial = quadMat;
        m_Camera.cullingMask = 1 << 30;
        RenderAndSample("depth85.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));
        m_Camera.cullingMask = 0;
        DestroyImmediate(quad);
        DestroyImmediate(quadMat);

        // 5. Orthographic camera controls: default far=100, small far=1 with near-far quad and edge sample,
        // and non-square 128x64 (aspect=2) viewport.
        m_Camera.orthographic = true;
        m_Camera.orthographicSize = 5f;
        RenderAndSample("ortho.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));

        // 5b. Orthographic small farClipPlane=1 with opaque quad at z=0.98 and edge pixel (2, 32).
        m_Camera.nearClipPlane = 0.1f;
        m_Camera.farClipPlane = 1.0f;
        var orthoQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        orthoQuad.layer = 30;
        orthoQuad.transform.position = new Vector3(0f, 0f, 0.98f);
        orthoQuad.transform.localScale = new Vector3(2f, 2f, 1f);
        var orthoQuadMat = new Material(Shader.Find("Unlit/Color"));
        orthoQuadMat.color = new Color(1f, 0f, 1f, 1f);
        orthoQuad.GetComponent<Renderer>().sharedMaterial = orthoQuadMat;
        m_Camera.cullingMask = 1 << 30;
        m_Camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.LookRotation(Vector3.forward, Vector3.up));
        m_Camera.Render();
        var prevRt = RenderTexture.active;
        RenderTexture.active = m_Target;
        m_Read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0, false);
        m_Read.Apply(false, false);
        RenderTexture.active = prevRt;
        Sample("ortho.far1.center", 32, 32);
        Sample("ortho.far1.edgeL", 2, 32);
        Sample("ortho.far1.tl", 12, 52);
        m_Camera.cullingMask = 0;
        DestroyImmediate(orthoQuad);
        DestroyImmediate(orthoQuadMat);
        m_Camera.nearClipPlane = 0.3f;
        m_Camera.farClipPlane = 100f;

        // 5c. Orthographic non-square 128x64 (aspect = 2.0).
        var wideTarget = new RenderTexture(128, 64, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        wideTarget.Create();
        var wideRead = new Texture2D(128, 64, TextureFormat.RGBA32, false, false);
        m_Camera.targetTexture = wideTarget;
        m_Camera.aspect = 2f;
        m_Camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.LookRotation(Vector3.forward, Vector3.up));
        m_Camera.Render();
        RenderTexture.active = wideTarget;
        wideRead.ReadPixels(new Rect(0, 0, 128, 64), 0, 0, false);
        wideRead.Apply(false, false);
        RenderTexture.active = prevRt;
        Color wc = wideRead.GetPixel(64, 32); RecFloats("ortho.wide.center", wc.r, wc.g, wc.b);
        Color wl = wideRead.GetPixel(16, 32); RecFloats("ortho.wide.left", wl.r, wl.g, wl.b);
        Color wr = wideRead.GetPixel(112, 32); RecFloats("ortho.wide.right", wr.r, wr.g, wr.b);
        Color wt = wideRead.GetPixel(64, 56); RecFloats("ortho.wide.top", wt.r, wt.g, wt.b);
        Color wb = wideRead.GetPixel(64, 8); RecFloats("ortho.wide.bottom", wb.r, wb.g, wb.b);
        m_Camera.targetTexture = m_Target;
        m_Camera.aspect = 1f;
        wideTarget.Release();
        DestroyImmediate(wideTarget);
        DestroyImmediate(wideRead);
        m_Camera.orthographic = false;

        // 6. DynamicGI.UpdateEnvironment ambient SH capture from 6-sided skybox.
        DynamicGI.UpdateEnvironment();
        var sh = RenderSettings.ambientProbe;
        RecFloats("ambient.sh.L0", sh[0, 0], sh[1, 0], sh[2, 0]);
        RecFloats("ambient.sh.L1y", sh[0, 1], sh[1, 1], sh[2, 1]);
        RecFloats("ambient.sh.L1z", sh[0, 2], sh[1, 2], sh[2, 2]);
        RecFloats("ambient.sh.L1x", sh[0, 3], sh[1, 3], sh[2, 3]);

        // 7. Camera.RenderToCubemap capture of all 6 faces.
        var cube = new Cubemap(32, TextureFormat.RGBA32, false);
        m_Camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        m_Camera.targetTexture = null;
        m_Camera.RenderToCubemap(cube, 63);
        foreach (CubemapFace face in new[]
        {
            CubemapFace.PositiveX, CubemapFace.NegativeX,
            CubemapFace.PositiveY, CubemapFace.NegativeY,
            CubemapFace.PositiveZ, CubemapFace.NegativeZ,
        })
        {
            Color c = cube.GetPixel(face, 16, 16);
            Color tl = cube.GetPixel(face, 6, 26);
            RecFloats("cubemap." + face + ".center", c.r, c.g, c.b);
            RecFloats("cubemap." + face + ".tl", tl.r, tl.g, tl.b);
        }
        DestroyImmediate(cube);
        m_Camera.targetTexture = m_Target;

        // 8. SRP DrawSkybox and CreateSkyboxRendererList paths.
        var prevRp = GraphicsSettings.defaultRenderPipeline;
        var rpAsset = ScriptableObject.CreateInstance<MinimalSkyPipelineAsset>();
        try
        {
            GraphicsSettings.defaultRenderPipeline = rpAsset;
            rpAsset.UseRendererList = false;
            RenderAndSample("srp.drawSkybox.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));
            RenderAndSample("srp.drawSkybox.posX", Quaternion.LookRotation(Vector3.right, Vector3.up));
            rpAsset.UseRendererList = true;
            rpAsset.UseCustomMatrices = false;
            RenderAndSample("srp.rendererList.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));
            RenderAndSample("srp.rendererList.posX", Quaternion.LookRotation(Vector3.right, Vector3.up));

            // 8b. 3-arg CreateSkyboxRendererList(cam, customProj, customView): custom 45-deg FOV looking +X.
            rpAsset.UseCustomMatrices = true;
            rpAsset.CustomProjection = Matrix4x4.Perspective(45f, 1f, 0.3f, 100f);
            rpAsset.CustomView = Matrix4x4.Scale(new Vector3(1f, 1f, -1f))
                * Matrix4x4.TRS(Vector3.zero, Quaternion.LookRotation(Vector3.right, Vector3.up), Vector3.one).inverse;
            RenderAndSample("srp.customMatrices.fov45PosX", Quaternion.LookRotation(Vector3.forward, Vector3.up));

            // 8c. 3-arg CreateSkyboxRendererList with translated view origin (500, 0, 0) while camera sits at (0, 0, 0).
            rpAsset.CustomProjection = Matrix4x4.Perspective(90f, 1f, 0.3f, 100f);
            rpAsset.CustomView = Matrix4x4.Scale(new Vector3(1f, 1f, -1f))
                * Matrix4x4.TRS(new Vector3(500f, 0f, 0f), Quaternion.LookRotation(Vector3.forward, Vector3.up), Vector3.one).inverse;
            RenderAndSample("srp.customMatrices.translatedView", Quaternion.LookRotation(Vector3.forward, Vector3.up));

            // 8d. 3-arg CreateSkyboxRendererList on orthographic camera with custom perspective projection.
            m_Camera.orthographic = true;
            rpAsset.CustomProjection = Matrix4x4.Perspective(45f, 1f, 0.3f, 100f);
            rpAsset.CustomView = Matrix4x4.Scale(new Vector3(1f, 1f, -1f))
                * Matrix4x4.TRS(Vector3.zero, Quaternion.LookRotation(Vector3.right, Vector3.up), Vector3.one).inverse;
            RenderAndSample("srp.customMatrices.orthoCam", Quaternion.LookRotation(Vector3.forward, Vector3.up));
            m_Camera.orthographic = false;
            rpAsset.UseCustomMatrices = false;
        }
        finally
        {
            GraphicsSettings.defaultRenderPipeline = prevRp;
            DestroyImmediate(rpAsset);
        }

        // 9. Shader classification controls: 6-pass Queue=Geometry/RenderType=Opaque with vs without "Skybox" in name.
        var skyNameShader = Shader.Find("Custom/SkyboxNameControl");
        var nonSkyShader = Shader.Find("Custom/SixPassOpaqueControl");
        if (skyNameShader != null && nonSkyShader != null)
        {
            var skyNameMat = new Material(skyNameShader);
            var nonSkyMat = new Material(nonSkyShader);
            try
            {
                RenderSettings.skybox = skyNameMat;
                RenderAndSample("classify.skyName.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));
                RenderAndSample("classify.skyName.posX", Quaternion.LookRotation(Vector3.right, Vector3.up));

                RenderSettings.skybox = nonSkyMat;
                RenderAndSample("classify.nonSky.posZ", Quaternion.LookRotation(Vector3.forward, Vector3.up));
                RenderAndSample("classify.nonSky.posX", Quaternion.LookRotation(Vector3.right, Vector3.up));
            }
            finally
            {
                RenderSettings.skybox = m_Sky;
                DestroyImmediate(skyNameMat);
                DestroyImmediate(nonSkyMat);
            }
        }

        RenderSettings.skybox = prevSky;
        RenderSettings.ambientMode = prevAmbientMode;
        RenderSettings.ambientIntensity = prevAmbientIntensity;

        m_Out.Append("{\"k\":\"complete\",\"v\":true}\n");
        string outDir = Environment.GetEnvironmentVariable("SKYBOX_6_SIDED_OUT");
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "values.jsonl"), m_Out.ToString());
        }

        m_Camera.targetTexture = null;
        m_Target.Release();
        DestroyImmediate(m_Target);
        DestroyImmediate(m_Read);
        DestroyImmediate(m_Sky);
        foreach (var t in m_Faces) DestroyImmediate(t);

#if UNITY_EDITOR
        UnityEditor.EditorApplication.Exit(0);
#else
        Application.Quit(0);
#endif
    }
}
