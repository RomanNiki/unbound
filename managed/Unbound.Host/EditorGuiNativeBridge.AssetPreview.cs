using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using EditorSession = Unbound.Editor.EditorSession;

namespace Unbound.Host;

public static unsafe partial class EditorGuiNativeBridge
{
    // ── Offscreen GPU Asset Preview Renderer (Zero CPU Pixel Readback) ────────────────────────

    static Scene s_AssetPreviewScene;
    static Camera? s_AssetPreviewCamera;
    static Light? s_AssetPreviewKeyLight;
    static Light? s_AssetPreviewFillLight;
    static RenderTexture? s_AssetPreviewRt;
    static readonly RenderTexture?[] s_AssetThumbnailRts = new RenderTexture?[8];
    static int s_AssetThumbnailRtCursor;
    static GameObject? s_AssetPreviewPrimitiveGo;
    static MeshFilter? s_AssetPreviewPrimitiveFilter;
    static MeshRenderer? s_AssetPreviewPrimitiveRenderer;
    static readonly Mesh?[] s_AssetPreviewMeshes = new Mesh?[4]; // 0=Sphere, 1=Cube, 2=Cylinder, 3=Torus
    static Material? s_AssetPreviewDefaultMaterial;
    static GameObject? s_AssetPreviewObjectRoot;
    static string? s_AssetPreviewObjectPath;
    static int s_AssetPreviewObjectMainId;
    static Bounds s_AssetPreviewObjectBounds;
    static int s_AssetPreviewObjectVerts;
    static int s_AssetPreviewObjectTris;
    static int s_AssetPreviewObjectSubmeshes;
    static int s_AssetPreviewDomainGen = -1;
    static long s_AssetPreviewSessionGen = -1;
    static readonly List<Camera> s_AssetPreviewCameraList = new(1);

    // ── Audio Preview State ───────────────────────────────────────────────────────────────────

    static ulong s_AudioPreviewVoiceHandle;
    static string? s_AudioPreviewClipPath;
    static AudioClip? s_AudioPreviewClip;
    static bool s_AudioPreviewLoop;
    static bool s_AudioPreviewPlaying;
    static bool s_AudioPreviewPaused;
    static double s_AudioPreviewStartedDsp;
    static float s_AudioPreviewPauseOffset;
    static int s_AudioPreviewDomainGen = -1;
    static long s_AudioPreviewSessionGen = -1;

    static void ResetAssetPreviewIfStale()
    {
        if (s_AssetPreviewDomainGen == GameDomain.Generation
            && s_AssetPreviewSessionGen == EditorSession.SessionGeneration
            && s_AssetPreviewScene.IsValid())
        {
            return;
        }
        DisposeAssetPreviewResources();
        s_AssetPreviewDomainGen = GameDomain.Generation;
        s_AssetPreviewSessionGen = EditorSession.SessionGeneration;
    }

    static void InvalidateAssetPreviewObjectCache(string? path = null)
    {
        if (path != null
            && !string.Equals(s_AssetPreviewObjectPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed)
        {
            try { Object.DestroyImmediate(s_AssetPreviewObjectRoot); } catch { }
        }
        s_AssetPreviewObjectRoot = null;
        s_AssetPreviewObjectPath = null;
        s_AssetPreviewObjectMainId = 0;
    }

    static void ResetAudioPreviewIfStale()
    {
        if (s_AudioPreviewDomainGen == GameDomain.Generation
            && s_AudioPreviewSessionGen == EditorSession.SessionGeneration)
        {
            return;
        }
        DisposeAudioPreviewResources();
        s_AudioPreviewDomainGen = GameDomain.Generation;
        s_AudioPreviewSessionGen = EditorSession.SessionGeneration;
    }

    static void DisposeAudioPreviewResources()
    {
        if (s_AudioPreviewVoiceHandle != 0)
        {
            try
            {
                AudioBackend.Current.Command(s_AudioPreviewVoiceHandle, new AudioSourceCommand { Kind = AudioCommandKind.Stop });
                AudioBackend.Current.ReleaseSource(s_AudioPreviewVoiceHandle);
            }
            catch { }
            s_AudioPreviewVoiceHandle = 0;
        }
        s_AudioPreviewClipPath = null;
        s_AudioPreviewClip = null;
        s_AudioPreviewLoop = false;
        s_AudioPreviewPlaying = false;
        s_AudioPreviewPaused = false;
        s_AudioPreviewStartedDsp = 0.0;
        s_AudioPreviewPauseOffset = 0f;
    }

    internal static void DisposeAssetPreviewResourcesForTests() => DisposeAssetPreviewResources();

    static void DisposeAssetPreviewResources()
    {
        DisposeAudioPreviewResources();
        InvalidateAssetPreviewObjectCache();

        if (s_AssetPreviewPrimitiveGo != null && !s_AssetPreviewPrimitiveGo.m_Destroyed)
        {
            try { Object.DestroyImmediate(s_AssetPreviewPrimitiveGo); } catch { }
        }
        s_AssetPreviewPrimitiveGo = null;
        s_AssetPreviewPrimitiveFilter = null;
        s_AssetPreviewPrimitiveRenderer = null;

        for (int i = 0; i < s_AssetPreviewMeshes.Length; i++)
        {
            if (s_AssetPreviewMeshes[i] != null && !s_AssetPreviewMeshes[i]!.m_Destroyed)
            {
                try { Object.DestroyImmediate(s_AssetPreviewMeshes[i]!); } catch { }
            }
            s_AssetPreviewMeshes[i] = null;
        }
        if (s_AssetPreviewDefaultMaterial != null && !s_AssetPreviewDefaultMaterial.m_Destroyed)
        {
            try { Object.DestroyImmediate(s_AssetPreviewDefaultMaterial); } catch { }
        }
        s_AssetPreviewDefaultMaterial = null;

        if (s_AssetPreviewCamera != null && !s_AssetPreviewCamera.m_Destroyed)
        {
            try { Object.DestroyImmediate(s_AssetPreviewCamera.gameObject); } catch { }
        }
        s_AssetPreviewCamera = null;

        if (s_AssetPreviewKeyLight != null && !s_AssetPreviewKeyLight.m_Destroyed)
        {
            try { Object.DestroyImmediate(s_AssetPreviewKeyLight.gameObject); } catch { }
        }
        s_AssetPreviewKeyLight = null;

        if (s_AssetPreviewFillLight != null && !s_AssetPreviewFillLight.m_Destroyed)
        {
            try { Object.DestroyImmediate(s_AssetPreviewFillLight.gameObject); } catch { }
        }
        s_AssetPreviewFillLight = null;

        if (s_AssetPreviewRt != null && !s_AssetPreviewRt.m_Destroyed)
        {
            try { s_AssetPreviewRt.Release(); Object.DestroyImmediate(s_AssetPreviewRt); } catch { }
        }
        s_AssetPreviewRt = null;

        for (int i = 0; i < s_AssetThumbnailRts.Length; i++)
        {
            if (s_AssetThumbnailRts[i] != null && !s_AssetThumbnailRts[i]!.m_Destroyed)
            {
                try { s_AssetThumbnailRts[i]!.Release(); Object.DestroyImmediate(s_AssetThumbnailRts[i]!); } catch { }
            }
            s_AssetThumbnailRts[i] = null;
        }
        s_AssetThumbnailRtCursor = 0;

        if (s_AssetPreviewScene.IsValid())
        {
            try { EditorSceneManager.ClosePreviewScene(s_AssetPreviewScene); } catch { }
            s_AssetPreviewScene = default;
        }
    }

    static void EnsureAssetPreviewScene(int width, int height)
    {
        ResetAssetPreviewIfStale();
        width = Math.Clamp(width, 64, 1024);
        height = Math.Clamp(height, 64, 1024);

        if (!s_AssetPreviewScene.IsValid())
            s_AssetPreviewScene = EditorSceneManager.NewPreviewScene();

        if (s_AssetPreviewRt == null || s_AssetPreviewRt.m_Destroyed
            || s_AssetPreviewRt.width != width || s_AssetPreviewRt.height != height)
        {
            if (s_AssetPreviewRt != null && !s_AssetPreviewRt.m_Destroyed)
            {
                try { s_AssetPreviewRt.Release(); Object.DestroyImmediate(s_AssetPreviewRt); } catch { }
            }
            s_AssetPreviewRt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32)
            {
                name = "__UnboundAssetPreviewRT",
                hideFlags = HideFlags.HideAndDontSave,
                antiAliasing = 1,
                useMipMap = false,
                autoGenerateMips = false,
            };
            s_AssetPreviewRt.Create();
        }

        if (s_AssetPreviewCamera == null || s_AssetPreviewCamera.m_Destroyed)
        {
            var camGo = new GameObject("__UnboundAssetPreviewCamera")
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            SceneManager.MoveGameObjectToScene(camGo, s_AssetPreviewScene);
            s_AssetPreviewCamera = camGo.AddComponent<Camera>();
            s_AssetPreviewCamera.enabled = false;
            s_AssetPreviewCamera.cameraType = CameraType.Preview;
            s_AssetPreviewCamera.clearFlags = CameraClearFlags.SolidColor;
            s_AssetPreviewCamera.backgroundColor = new Color(0.18f, 0.19f, 0.21f, 1f);
            s_AssetPreviewCamera.fieldOfView = 30f;
            s_AssetPreviewCamera.nearClipPlane = 0.05f;
            s_AssetPreviewCamera.farClipPlane = 500f;
            s_AssetPreviewCamera.allowMSAA = false;
            s_AssetPreviewCamera.allowHDR = false;
        }
        s_AssetPreviewCamera.targetTexture = s_AssetPreviewRt;
        s_AssetPreviewCamera.overrideSceneCullingMask = EditorSceneManager.GetSceneCullingMask(s_AssetPreviewScene);

        if (s_AssetPreviewKeyLight == null || s_AssetPreviewKeyLight.m_Destroyed)
        {
            var keyGo = new GameObject("__UnboundAssetPreviewKeyLight")
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            SceneManager.MoveGameObjectToScene(keyGo, s_AssetPreviewScene);
            keyGo.transform.rotation = Quaternion.Euler(35f, -35f, 0f);
            s_AssetPreviewKeyLight = keyGo.AddComponent<Light>();
            s_AssetPreviewKeyLight.type = LightType.Directional;
            s_AssetPreviewKeyLight.color = new Color(1.0f, 0.98f, 0.95f, 1f);
            s_AssetPreviewKeyLight.intensity = 1.25f;
            s_AssetPreviewKeyLight.shadows = LightShadows.None;
        }

        if (s_AssetPreviewFillLight == null || s_AssetPreviewFillLight.m_Destroyed)
        {
            var fillGo = new GameObject("__UnboundAssetPreviewFillLight")
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            SceneManager.MoveGameObjectToScene(fillGo, s_AssetPreviewScene);
            fillGo.transform.rotation = Quaternion.Euler(-20f, 145f, 0f);
            s_AssetPreviewFillLight = fillGo.AddComponent<Light>();
            s_AssetPreviewFillLight.type = LightType.Directional;
            s_AssetPreviewFillLight.color = new Color(0.55f, 0.65f, 0.80f, 1f);
            s_AssetPreviewFillLight.intensity = 0.55f;
            s_AssetPreviewFillLight.shadows = LightShadows.None;
        }
    }

    static Mesh GetOrCreatePreviewPrimitiveMesh(int shape)
    {
        int idx = Math.Clamp(shape, 0, 3);
        if (s_AssetPreviewMeshes[idx] is { } existing && !existing.m_Destroyed)
            return existing;

        Mesh mesh;
        if (idx == 3)
        {
            mesh = BuildTorusMesh(0.42f, 0.17f, 36, 20);
        }
        else
        {
            var pt = idx switch
            {
                1 => PrimitiveType.Cube,
                2 => PrimitiveType.Cylinder,
                _ => PrimitiveType.Sphere,
            };
            var builtin = Primitives.MeshOf(pt);
            mesh = builtin != null
                ? Object.Instantiate(builtin)
                : BuildTorusMesh(0.42f, 0.17f, 24, 14);
        }
        mesh.hideFlags = HideFlags.HideAndDontSave;
        s_AssetPreviewMeshes[idx] = mesh;
        return mesh;
    }

    static Mesh BuildTorusMesh(float majorRadius, float minorRadius, int majorSegs, int minorSegs)
    {
        int vertCount = (majorSegs + 1) * (minorSegs + 1);
        var verts = new Vector3[vertCount];
        var norms = new Vector3[vertCount];
        var uvs = new Vector2[vertCount];
        var tris = new int[majorSegs * minorSegs * 6];

        int v = 0;
        for (int i = 0; i <= majorSegs; i++)
        {
            float u = (float)i / majorSegs;
            float theta = u * MathF.PI * 2f;
            float cosT = MathF.Cos(theta);
            float sinT = MathF.Sin(theta);
            for (int j = 0; j <= minorSegs; j++)
            {
                float w = (float)j / minorSegs;
                float phi = w * MathF.PI * 2f;
                float cosP = MathF.Cos(phi);
                float sinP = MathF.Sin(phi);

                float r = majorRadius + minorRadius * cosP;
                verts[v] = new Vector3(r * cosT, minorRadius * sinP, r * sinT);
                norms[v] = new Vector3(cosP * cosT, sinP, cosP * sinT).normalized;
                uvs[v] = new Vector2(u * 2f, w);
                v++;
            }
        }

        int t = 0;
        int stride = minorSegs + 1;
        for (int i = 0; i < majorSegs; i++)
        {
            for (int j = 0; j < minorSegs; j++)
            {
                int a = i * stride + j;
                int b = (i + 1) * stride + j;
                int c = (i + 1) * stride + (j + 1);
                int d = i * stride + (j + 1);
                tris[t++] = a; tris[t++] = b; tris[t++] = c;
                tris[t++] = a; tris[t++] = c; tris[t++] = d;
            }
        }

        var mesh = new Mesh { name = "__UnboundPreviewTorus" };
        mesh.vertices = verts;
        mesh.normals = norms;
        mesh.uv = uvs;
        mesh.triangles = tris;
        mesh.RecalculateBounds();
        return mesh;
    }

    static void SetHideFlagsRecursive(GameObject go, HideFlags flags)
    {
        go.hideFlags = flags;
        var t = go.transform;
        for (int i = 0; i < t.childCount; i++)
            SetHideFlagsRecursive(t.GetChild(i).gameObject, flags);
    }

    static void ComputeHierarchyMeshStats(GameObject root, out Bounds bounds, out int verts, out int tris, out int submeshes)
    {
        verts = 0;
        tris = 0;
        submeshes = 0;
        bool hasBounds = false;
        bounds = new Bounds(Vector3.zero, Vector3.one);

        var mfs = root.GetComponentsInChildren<MeshFilter>(includeInactive: true);
        for (int i = 0; i < mfs.Length; i++)
        {
            var m = mfs[i].sharedMesh;
            if (m == null) continue;
            verts += m.vertexCount;
            submeshes += m.subMeshCount;
            for (int s = 0; s < m.subMeshCount; s++)
                tris += (int)(m.GetIndexCount(s) / 3);
        }

        var smrs = root.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true);
        for (int i = 0; i < smrs.Length; i++)
        {
            var m = smrs[i].sharedMesh;
            if (m == null) continue;
            verts += m.vertexCount;
            submeshes += m.subMeshCount;
            for (int s = 0; s < m.subMeshCount; s++)
                tris += (int)(m.GetIndexCount(s) / 3);
        }

        var renderers = root.GetComponentsInChildren<Renderer>(includeInactive: true);
        for (int i = 0; i < renderers.Length; i++)
        {
            var r = renderers[i];
            if (r == null) continue;
            var b = r.bounds;
            if (b.size.sqrMagnitude <= 1e-10f)
            {
                if (r.GetComponent<MeshFilter>() is { sharedMesh: { } mfMesh })
                {
                    var localB = mfMesh.bounds;
                    b = TransformBounds(r.transform.localToWorldMatrix, localB);
                }
            }
            if (!hasBounds)
            {
                bounds = b;
                hasBounds = true;
            }
            else
            {
                bounds.Encapsulate(b);
            }
        }
        if (!hasBounds)
            bounds = new Bounds(root.transform.position, Vector3.one);
    }

    static Bounds TransformBounds(Matrix4x4 m, Bounds local)
    {
        var c = m.MultiplyPoint3x4(local.center);
        var e = local.extents;
        var ax = m.MultiplyVector(new Vector3(e.x, 0, 0));
        var ay = m.MultiplyVector(new Vector3(0, e.y, 0));
        var az = m.MultiplyVector(new Vector3(0, 0, e.z));
        var ext = new Vector3(
            MathF.Abs(ax.x) + MathF.Abs(ay.x) + MathF.Abs(az.x),
            MathF.Abs(ax.y) + MathF.Abs(ay.y) + MathF.Abs(az.y),
            MathF.Abs(ax.z) + MathF.Abs(ay.z) + MathF.Abs(az.z));
        return new Bounds(c, ext * 2f);
    }

    static void RenderPreviewSceneNow(Bounds focusBounds, float yawDeg, float pitchDeg, float zoom, bool lightEnabled, bool wireframe)
    {
        if (s_AssetPreviewCamera == null || s_AssetPreviewRt == null) return;

        float radius = MathF.Max(focusBounds.extents.magnitude, 0.25f);
        float halfFovRad = s_AssetPreviewCamera.fieldOfView * 0.5f * Mathf.Deg2Rad;
        float baseDist = radius / MathF.Max(MathF.Sin(halfFovRad), 0.1f) * 1.18f;
        float dist = Math.Clamp(baseDist / Math.Clamp(zoom, 0.2f, 5.0f), radius * 0.5f, radius * 40f);

        float clampedPitch = Math.Clamp(pitchDeg, -85f, 85f);
        var rot = Quaternion.Euler(clampedPitch, yawDeg, 0f);
        var camPos = focusBounds.center - (rot * Vector3.forward) * dist;
        s_AssetPreviewCamera.transform.position = camPos;
        s_AssetPreviewCamera.transform.rotation = rot;
        s_AssetPreviewCamera.nearClipPlane = MathF.Max(0.01f, dist - radius * 4f);
        s_AssetPreviewCamera.farClipPlane = dist + radius * 10f;

        if (s_AssetPreviewKeyLight != null)
        {
            s_AssetPreviewKeyLight.enabled = true;
            s_AssetPreviewKeyLight.intensity = lightEnabled ? 1.3f : 0.85f;
            if (!lightEnabled)
                s_AssetPreviewKeyLight.transform.rotation = rot;
            else
                s_AssetPreviewKeyLight.transform.rotation = Quaternion.Euler(35f, yawDeg - 35f, 0f);
        }
        if (s_AssetPreviewFillLight != null)
        {
            s_AssetPreviewFillLight.enabled = lightEnabled;
            s_AssetPreviewFillLight.intensity = 0.55f;
            s_AssetPreviewFillLight.transform.rotation = Quaternion.Euler(-20f, yawDeg + 145f, 0f);
        }

        ulong prevLightMask = LightingGlobals.ActiveSceneCullingMask;
        bool prevIsoLight = LightingGlobals.UsePrefabIsolationEnvironment;
        bool prevWire = GL.wireframe;
        var prevActive = RenderTexture.SaveActive();
        try
        {
            ulong previewMask = EditorSceneManager.GetSceneCullingMask(s_AssetPreviewScene);
            s_AssetPreviewCamera.overrideSceneCullingMask = previewMask;
            LightingGlobals.ActiveSceneCullingMask = previewMask;
            LightingGlobals.UsePrefabIsolationEnvironment = true;

            GfxStream.BeginOffscreenFrame(QualitySettings.activeColorSpace);
            GfxStream.SyncDefaultRenderingLayer();
            GL.wireframe = wireframe;

            if (GraphicsSettings.currentRenderPipeline != null)
            {
                s_AssetPreviewCameraList.Clear();
                s_AssetPreviewCameraList.Add(s_AssetPreviewCamera);
                RenderPipelineManager.Render(s_AssetPreviewCameraList);
            }
            else
            {
                FrameBuilder.EmitLightingGlobals();
                FrameBuilder.RenderCamera(s_AssetPreviewCamera);
            }

            ulong rtHandle = TextureHandles.Of(s_AssetPreviewRt);
            GfxStream.PublishEditorPreview(rtHandle, isRenderTarget: true);
            GfxStream.Flush();
        }
        finally
        {
            GL.wireframe = prevWire;
            LightingGlobals.ActiveSceneCullingMask = prevLightMask;
            LightingGlobals.UsePrefabIsolationEnvironment = prevIsoLight;
            RenderTexture.RestoreActiveAndBind(prevActive);
        }
    }

    static BinVal OpAssetPreviewUpdate(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ReadUtf8(req, ref pos);
        int width = Math.Clamp(ReadI32(req, ref pos), 64, 1024);
        int height = Math.Clamp(ReadI32(req, ref pos), 64, 1024);
        float yaw = ReadF32(req, ref pos);
        float pitch = ReadF32(req, ref pos);
        float zoom = ReadF32(req, ref pos);
        int primitiveShape = ReadI32(req, ref pos); // 0=Sphere, 1=Cube, 2=Cylinder, 3=Torus
        bool lightEnabled = ReadU8(req, ref pos) != 0;
        bool wireframe = ReadU8(req, ref pos) != 0;

        if (string.IsNullOrEmpty(path))
        {
            GfxStream.PublishEditorPreview(0, isRenderTarget: false);
            GfxStream.Flush();
            return BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["kind"] = BinVal.Str("none"),
                ["textureHandle"] = BinVal.I64(0),
            });
        }

        path = ValidateGuiReadPath(path, "assetPath");
        if (!AssetDatabase.AssetPathExists(path))
            throw new GuiOpError("not_found", $"Asset '{path}' does not exist.");

        var mainAsset = AssetDatabase.LoadMainAssetAtPath(path);
        if (mainAsset == null)
        {
            return BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["kind"] = BinVal.Str("none"),
                ["textureHandle"] = BinVal.I64(0),
            });
        }

        // 1. 2D Texture / Sprite preview — publish direct GPU Texture2D handle (zero CPU copy!).
        Texture2D? tex2d = mainAsset as Texture2D;
        if (tex2d == null && mainAsset is Sprite sp)
            tex2d = sp.texture;
        if (tex2d == null)
        {
            var importer = AssetImporter.GetAtPath(path);
            if (importer is TextureImporter)
                tex2d = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }
        if (tex2d != null && !tex2d.m_Destroyed)
        {
            ulong handle = TextureHandles.Of(tex2d);
            GfxStream.PublishEditorPreview(handle, isRenderTarget: false);
            GfxStream.Flush();

            long memBytes = EstimateTextureMemoryBytes(tex2d.width, tex2d.height, tex2d.mipmapCount, tex2d.format);
            return BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["kind"] = BinVal.Str("texture"),
                ["textureHandle"] = BinVal.I64(unchecked((long)handle)),
                ["width"] = BinVal.I64(tex2d.width),
                ["height"] = BinVal.I64(tex2d.height),
                ["mipCount"] = BinVal.I64(Math.Max(1, tex2d.mipmapCount)),
                ["formatName"] = BinVal.Str(tex2d.format.ToString()),
                ["memoryBytes"] = BinVal.I64(memBytes),
                ["vertexCount"] = BinVal.I64(0),
                ["triangleCount"] = BinVal.I64(0),
                ["submeshCount"] = BinVal.I64(0),
            });
        }

        // 2. Material 3D preview (Sphere / Cube / Cylinder / Torus + Orbit + Light toggle)
        if (mainAsset is Material mat && !mat.m_Destroyed)
        {
            EnsureAssetPreviewScene(width, height);
            if (s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed)
                s_AssetPreviewObjectRoot.SetActive(false);

            if (s_AssetPreviewPrimitiveGo == null || s_AssetPreviewPrimitiveGo.m_Destroyed)
            {
                s_AssetPreviewPrimitiveGo = new GameObject("__UnboundPreviewPrimitive")
                {
                    hideFlags = HideFlags.HideAndDontSave,
                };
                SceneManager.MoveGameObjectToScene(s_AssetPreviewPrimitiveGo, s_AssetPreviewScene);
                s_AssetPreviewPrimitiveFilter = s_AssetPreviewPrimitiveGo.AddComponent<MeshFilter>();
                s_AssetPreviewPrimitiveRenderer = s_AssetPreviewPrimitiveGo.AddComponent<MeshRenderer>();
            }
            s_AssetPreviewPrimitiveGo.SetActive(true);
            s_AssetPreviewPrimitiveGo.transform.position = Vector3.zero;
            s_AssetPreviewPrimitiveGo.transform.rotation = Quaternion.identity;
            s_AssetPreviewPrimitiveGo.transform.localScale = Vector3.one;

            var primMesh = GetOrCreatePreviewPrimitiveMesh(primitiveShape);
            s_AssetPreviewPrimitiveFilter!.sharedMesh = primMesh;
            s_AssetPreviewPrimitiveRenderer!.sharedMaterial = mat;

            var bounds = primMesh.bounds.size.sqrMagnitude > 1e-6f
                ? primMesh.bounds
                : new Bounds(Vector3.zero, Vector3.one);
            RenderPreviewSceneNow(bounds, yaw, pitch, zoom, lightEnabled, wireframe);

            ulong rtHandle = TextureHandles.Of(s_AssetPreviewRt!);
            int triCount = 0;
            for (int s = 0; s < primMesh.subMeshCount; s++)
                triCount += (int)(primMesh.GetIndexCount(s) / 3);

            return BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["kind"] = BinVal.Str("material"),
                ["textureHandle"] = BinVal.I64(unchecked((long)rtHandle)),
                ["width"] = BinVal.I64(s_AssetPreviewRt!.width),
                ["height"] = BinVal.I64(s_AssetPreviewRt.height),
                ["mipCount"] = BinVal.I64(1),
                ["formatName"] = BinVal.Str(mat.shader != null ? (mat.shader.name ?? "") : "None"),
                ["memoryBytes"] = BinVal.I64(0),
                ["vertexCount"] = BinVal.I64(primMesh.vertexCount),
                ["triangleCount"] = BinVal.I64(triCount),
                ["submeshCount"] = BinVal.I64(primMesh.subMeshCount),
                ["boundsX"] = BinVal.F64(bounds.size.x),
                ["boundsY"] = BinVal.F64(bounds.size.y),
                ["boundsZ"] = BinVal.F64(bounds.size.z),
            });
        }

        // 3. Model / Prefab / Mesh 3D preview (cached preview instance in isolated preview scene)
        if (mainAsset is GameObject || mainAsset is Mesh)
        {
            EnsureAssetPreviewScene(width, height);
            if (s_AssetPreviewPrimitiveGo != null && !s_AssetPreviewPrimitiveGo.m_Destroyed)
                s_AssetPreviewPrimitiveGo.SetActive(false);

            int mainAssetId = mainAsset.GetInstanceID();
            if (!string.Equals(s_AssetPreviewObjectPath, path, StringComparison.Ordinal)
                || s_AssetPreviewObjectMainId != mainAssetId
                || s_AssetPreviewObjectRoot == null || s_AssetPreviewObjectRoot.m_Destroyed)
            {
                InvalidateAssetPreviewObjectCache();
                s_AssetPreviewObjectPath = path;
                s_AssetPreviewObjectMainId = mainAssetId;

                if (mainAsset is GameObject assetGo)
                {
                    // Instantiate under an inactive temporary holder inside s_AssetPreviewScene
                    // so Awake/OnEnable never fire and the user's active scene is never touched.
                    var holder = new GameObject("__UnboundPreviewHolder");
                    holder.SetActive(false);
                    SceneManager.MoveGameObjectToScene(holder, s_AssetPreviewScene);
                    GameObject inst;
                    try
                    {
                        inst = Object.Instantiate(assetGo, holder.transform);
                        inst.name = "__UnboundPreviewObject";
                        SanitizePreviewHierarchy(inst);
                        inst.SetActive(false);
                        inst.transform.SetParent(null, worldPositionStays: false);
                        SetHideFlagsRecursive(inst, HideFlags.HideAndDontSave);
                        SceneManager.MoveGameObjectToScene(inst, s_AssetPreviewScene);
                        inst.SetActive(true);
                    }
                    finally
                    {
                        try { Object.DestroyImmediate(holder); } catch { }
                    }
                    s_AssetPreviewObjectRoot = inst;
                }
                else if (mainAsset is Mesh assetMesh)
                {
                    var meshGo = new GameObject("__UnboundPreviewMesh")
                    {
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    SceneManager.MoveGameObjectToScene(meshGo, s_AssetPreviewScene);
                    var mf = meshGo.AddComponent<MeshFilter>();
                    mf.sharedMesh = assetMesh;
                    var mr = meshGo.AddComponent<MeshRenderer>();
                    if (s_AssetPreviewDefaultMaterial == null || s_AssetPreviewDefaultMaterial.m_Destroyed)
                    {
                        var defaultShader = Shader.Find("Standard") ?? Shader.Find("Diffuse") ?? Shader.Find("Unlit/Color");
                        if (defaultShader != null)
                            s_AssetPreviewDefaultMaterial = new Material(defaultShader) { hideFlags = HideFlags.HideAndDontSave };
                    }
                    if (s_AssetPreviewDefaultMaterial != null)
                        mr.sharedMaterial = s_AssetPreviewDefaultMaterial;
                    s_AssetPreviewObjectRoot = meshGo;
                }

                if (s_AssetPreviewObjectRoot != null)
                {
                    ComputeHierarchyMeshStats(
                        s_AssetPreviewObjectRoot,
                        out s_AssetPreviewObjectBounds,
                        out s_AssetPreviewObjectVerts,
                        out s_AssetPreviewObjectTris,
                        out s_AssetPreviewObjectSubmeshes);
                }
            }

            if (s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed)
            {
                s_AssetPreviewObjectRoot.SetActive(true);
                RenderPreviewSceneNow(s_AssetPreviewObjectBounds, yaw, pitch, zoom, lightEnabled, wireframe);
                ulong rtHandle = TextureHandles.Of(s_AssetPreviewRt!);
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["kind"] = BinVal.Str(path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ? "prefab" : "model"),
                    ["textureHandle"] = BinVal.I64(unchecked((long)rtHandle)),
                    ["width"] = BinVal.I64(s_AssetPreviewRt!.width),
                    ["height"] = BinVal.I64(s_AssetPreviewRt.height),
                    ["mipCount"] = BinVal.I64(1),
                    ["formatName"] = BinVal.Str(mainAsset.GetType().Name),
                    ["memoryBytes"] = BinVal.I64(0),
                    ["vertexCount"] = BinVal.I64(s_AssetPreviewObjectVerts),
                    ["triangleCount"] = BinVal.I64(s_AssetPreviewObjectTris),
                    ["submeshCount"] = BinVal.I64(s_AssetPreviewObjectSubmeshes),
                    ["boundsX"] = BinVal.F64(s_AssetPreviewObjectBounds.size.x),
                    ["boundsY"] = BinVal.F64(s_AssetPreviewObjectBounds.size.y),
                    ["boundsZ"] = BinVal.F64(s_AssetPreviewObjectBounds.size.z),
                });
            }
        }

        // 4. AudioClip returns kind="audio" (rendered natively by waveform preview pane).
        if (mainAsset is AudioClip)
        {
            GfxStream.PublishEditorPreview(0, isRenderTarget: false);
            GfxStream.Flush();
            return BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["kind"] = BinVal.Str("audio"),
                ["textureHandle"] = BinVal.I64(0),
            });
        }

        GfxStream.PublishEditorPreview(0, isRenderTarget: false);
        GfxStream.Flush();
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["kind"] = BinVal.Str("none"),
            ["textureHandle"] = BinVal.I64(0),
        });
    }

    // ── E014: Project Browser GPU Thumbnail Renderer (Isolated 4-slot RT ring, zero CPU readback) ──

    static RenderTexture AcquireThumbnailRenderTarget(int size)
    {
        size = Math.Clamp(size, 32, 256);
        int idx = s_AssetThumbnailRtCursor % s_AssetThumbnailRts.Length;
        s_AssetThumbnailRtCursor = (idx + 1) % s_AssetThumbnailRts.Length;
        var rt = s_AssetThumbnailRts[idx];
        if (rt == null || rt.m_Destroyed || rt.width != size || rt.height != size)
        {
            if (rt != null && !rt.m_Destroyed)
            {
                try { rt.Release(); Object.DestroyImmediate(rt); } catch { }
            }
            rt = new RenderTexture(size, size, 24, RenderTextureFormat.ARGB32)
            {
                name = $"__UnboundAssetThumbnailRT_{idx}",
                hideFlags = HideFlags.HideAndDontSave,
                antiAliasing = 1,
                useMipMap = false,
                autoGenerateMips = false,
            };
            rt.Create();
            s_AssetThumbnailRts[idx] = rt;
        }
        return rt;
    }

    static void RenderThumbnailSceneToTarget(RenderTexture targetRt, Bounds focusBounds, float yawDeg, float pitchDeg, float zoom)
    {
        if (s_AssetPreviewCamera == null || targetRt == null) return;

        var prevTarget = s_AssetPreviewCamera.targetTexture;
        var prevBg = s_AssetPreviewCamera.backgroundColor;
        ulong prevLightMask = LightingGlobals.ActiveSceneCullingMask;
        bool prevIsoLight = LightingGlobals.UsePrefabIsolationEnvironment;
        bool prevWire = GL.wireframe;
        var prevActive = RenderTexture.SaveActive();
        try
        {
            s_AssetPreviewCamera.targetTexture = targetRt;
            s_AssetPreviewCamera.backgroundColor = new Color(0.16f, 0.17f, 0.19f, 1f);

            float radius = MathF.Max(focusBounds.extents.magnitude, 0.25f);
            float halfFovRad = s_AssetPreviewCamera.fieldOfView * 0.5f * Mathf.Deg2Rad;
            float baseDist = radius / MathF.Max(MathF.Sin(halfFovRad), 0.1f) * 1.15f;
            float dist = Math.Clamp(baseDist / Math.Clamp(zoom, 0.2f, 5.0f), radius * 0.5f, radius * 40f);

            float clampedPitch = Math.Clamp(pitchDeg, -85f, 85f);
            var rot = Quaternion.Euler(clampedPitch, yawDeg, 0f);
            s_AssetPreviewCamera.transform.position = focusBounds.center - (rot * Vector3.forward) * dist;
            s_AssetPreviewCamera.transform.rotation = rot;
            s_AssetPreviewCamera.nearClipPlane = MathF.Max(0.01f, dist - radius * 4f);
            s_AssetPreviewCamera.farClipPlane = dist + radius * 10f;

            if (s_AssetPreviewKeyLight != null)
            {
                s_AssetPreviewKeyLight.enabled = true;
                s_AssetPreviewKeyLight.intensity = 1.3f;
                s_AssetPreviewKeyLight.transform.rotation = Quaternion.Euler(35f, yawDeg - 35f, 0f);
            }
            if (s_AssetPreviewFillLight != null)
            {
                s_AssetPreviewFillLight.enabled = true;
                s_AssetPreviewFillLight.intensity = 0.55f;
                s_AssetPreviewFillLight.transform.rotation = Quaternion.Euler(-20f, yawDeg + 145f, 0f);
            }

            ulong previewMask = EditorSceneManager.GetSceneCullingMask(s_AssetPreviewScene);
            s_AssetPreviewCamera.overrideSceneCullingMask = previewMask;
            LightingGlobals.ActiveSceneCullingMask = previewMask;
            LightingGlobals.UsePrefabIsolationEnvironment = true;

            GfxStream.BeginOffscreenFrame(QualitySettings.activeColorSpace);
            GfxStream.SyncDefaultRenderingLayer();
            GL.wireframe = false;

            if (GraphicsSettings.currentRenderPipeline != null)
            {
                s_AssetPreviewCameraList.Clear();
                s_AssetPreviewCameraList.Add(s_AssetPreviewCamera);
                RenderPipelineManager.Render(s_AssetPreviewCameraList);
            }
            else
            {
                FrameBuilder.EmitLightingGlobals();
                FrameBuilder.RenderCamera(s_AssetPreviewCamera);
            }

            ulong rtHandle = TextureHandles.Of(targetRt);
            GfxStream.PublishEditorPreview(rtHandle, isRenderTarget: true, isThumbnail: true);
            GfxStream.Flush();
        }
        finally
        {
            GL.wireframe = prevWire;
            LightingGlobals.ActiveSceneCullingMask = prevLightMask;
            LightingGlobals.UsePrefabIsolationEnvironment = prevIsoLight;
            if (s_AssetPreviewCamera != null && !s_AssetPreviewCamera.m_Destroyed)
            {
                s_AssetPreviewCamera.targetTexture = prevTarget;
                s_AssetPreviewCamera.backgroundColor = prevBg;
            }
            RenderTexture.RestoreActiveAndBind(prevActive);
        }
    }

    static BinVal MakeIconThumbnailResponse(string path, int subAssetInstanceId) =>
        BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["path"] = BinVal.Str(path),
            ["subAssetId"] = BinVal.I64(subAssetInstanceId),
            ["kind"] = BinVal.Str("icon"),
            ["textureHandle"] = BinVal.I64(0),
            ["width"] = BinVal.I64(0),
            ["height"] = BinVal.I64(0),
            ["isRenderTarget"] = BinVal.Bool(false),
        });

    static BinVal OpAssetThumbnailRender(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ReadUtf8(req, ref pos);
        int subAssetInstanceId = ReadI32(req, ref pos);
        int size = Math.Clamp(ReadI32(req, ref pos), 32, 256);

        if (string.IsNullOrEmpty(path))
            return MakeIconThumbnailResponse("", subAssetInstanceId);

        path = ValidateGuiReadPath(path, "assetPath");
        if (!AssetDatabase.AssetPathExists(path))
            return MakeIconThumbnailResponse(path, subAssetInstanceId);

        Object? target = null;
        if (subAssetInstanceId != 0)
        {
            target = ObjectRegistry.FindById(subAssetInstanceId);
            if (target == null || target.m_Destroyed)
            {
                var reps = AssetDatabase.LoadAllAssetRepresentationsAtPath(path);
                for (int i = 0; i < reps.Length; i++)
                {
                    if (reps[i] != null && !reps[i].m_Destroyed && reps[i].GetInstanceID() == subAssetInstanceId)
                    {
                        target = reps[i];
                        break;
                    }
                }
            }
        }
        else
        {
            target = AssetDatabase.LoadMainAssetAtPath(path);
        }

        if (target == null || target.m_Destroyed)
            return MakeIconThumbnailResponse(path, subAssetInstanceId);

        // 1. Sprite (sub-asset or single-sprite texture): crop exact textureRect via GPU Graphics.Blit
        //    into a dedicated 128x128 thumbnail RT, or publish texture directly if full-rect.
        if (target is Sprite sp && sp.texture != null && !sp.texture.m_Destroyed)
        {
            var tex = sp.texture;
            var rect = sp.textureRect;
            float tw = MathF.Max(1f, tex.width);
            float th = MathF.Max(1f, tex.height);
            bool isFullRect = rect.width <= 0f || rect.height <= 0f
                || (rect.x <= 1f && rect.y <= 1f && rect.width >= tw - 2f && rect.height >= th - 2f);
            if (isFullRect)
            {
                ulong handle = TextureHandles.Of(tex);
                GfxStream.PublishEditorPreview(handle, isRenderTarget: false, isThumbnail: true);
                GfxStream.Flush();
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["path"] = BinVal.Str(path),
                    ["subAssetId"] = BinVal.I64(subAssetInstanceId),
                    ["kind"] = BinVal.Str("sprite"),
                    ["textureHandle"] = BinVal.I64(unchecked((long)handle)),
                    ["width"] = BinVal.I64(tex.width),
                    ["height"] = BinVal.I64(tex.height),
                    ["isRenderTarget"] = BinVal.Bool(false),
                });
            }
            var thumbRt = AcquireThumbnailRenderTarget(size);
            var prevActive = RenderTexture.SaveActive();
            try
            {
                GfxStream.BeginOffscreenFrame(QualitySettings.activeColorSpace);
                Vector2 scale = new Vector2(rect.width / tw, rect.height / th);
                Vector2 offset = new Vector2(rect.x / tw, rect.y / th);
                Graphics.Blit(tex, thumbRt, scale, offset);
                ulong rtHandle = TextureHandles.Of(thumbRt);
                GfxStream.PublishEditorPreview(rtHandle, isRenderTarget: true, isThumbnail: true);
                GfxStream.Flush();
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["path"] = BinVal.Str(path),
                    ["subAssetId"] = BinVal.I64(subAssetInstanceId),
                    ["kind"] = BinVal.Str("sprite"),
                    ["textureHandle"] = BinVal.I64(unchecked((long)rtHandle)),
                    ["width"] = BinVal.I64(Math.Max(1, (int)MathF.Round(rect.width))),
                    ["height"] = BinVal.I64(Math.Max(1, (int)MathF.Round(rect.height))),
                    ["isRenderTarget"] = BinVal.Bool(true),
                });
            }
            finally
            {
                RenderTexture.RestoreActiveAndBind(prevActive);
            }
        }

        // 2. Texture2D: zero-pass direct GPU texture handle publish.
        Texture2D? tex2d = target as Texture2D;
        if (tex2d == null && subAssetInstanceId == 0 && AssetImporter.GetAtPath(path) is TextureImporter)
            tex2d = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        if (tex2d != null && !tex2d.m_Destroyed)
        {
            ulong handle = TextureHandles.Of(tex2d);
            GfxStream.PublishEditorPreview(handle, isRenderTarget: false, isThumbnail: true);
            GfxStream.Flush();
            return BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["path"] = BinVal.Str(path),
                ["subAssetId"] = BinVal.I64(subAssetInstanceId),
                ["kind"] = BinVal.Str("texture"),
                ["textureHandle"] = BinVal.I64(unchecked((long)handle)),
                ["width"] = BinVal.I64(tex2d.width),
                ["height"] = BinVal.I64(tex2d.height),
                ["isRenderTarget"] = BinVal.Bool(false),
            });
        }

        // 3. Material: 3D sphere thumbnail in isolated thumbnail RT (preserves Inspector preview state).
        if (target is Material mat && !mat.m_Destroyed)
        {
            EnsureAssetPreviewScene(Math.Max(size, 64), Math.Max(size, 64));
            var thumbRt = AcquireThumbnailRenderTarget(size);
            bool prevObjActive = s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed && s_AssetPreviewObjectRoot.activeSelf;
            bool prevPrimActive = s_AssetPreviewPrimitiveGo != null && !s_AssetPreviewPrimitiveGo.m_Destroyed && s_AssetPreviewPrimitiveGo.activeSelf;
            var prevPrimMesh = s_AssetPreviewPrimitiveFilter != null ? s_AssetPreviewPrimitiveFilter.sharedMesh : null;
            var prevPrimMat = s_AssetPreviewPrimitiveRenderer != null ? s_AssetPreviewPrimitiveRenderer.sharedMaterial : null;
            try
            {
                if (s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed)
                    s_AssetPreviewObjectRoot.SetActive(false);
                if (s_AssetPreviewPrimitiveGo == null || s_AssetPreviewPrimitiveGo.m_Destroyed)
                {
                    s_AssetPreviewPrimitiveGo = new GameObject("__UnboundPreviewPrimitive") { hideFlags = HideFlags.HideAndDontSave };
                    SceneManager.MoveGameObjectToScene(s_AssetPreviewPrimitiveGo, s_AssetPreviewScene);
                    s_AssetPreviewPrimitiveFilter = s_AssetPreviewPrimitiveGo.AddComponent<MeshFilter>();
                    s_AssetPreviewPrimitiveRenderer = s_AssetPreviewPrimitiveGo.AddComponent<MeshRenderer>();
                }
                s_AssetPreviewPrimitiveGo.SetActive(true);
                s_AssetPreviewPrimitiveGo.transform.position = Vector3.zero;
                s_AssetPreviewPrimitiveGo.transform.rotation = Quaternion.identity;
                s_AssetPreviewPrimitiveGo.transform.localScale = Vector3.one;
                var sphere = GetOrCreatePreviewPrimitiveMesh(0);
                s_AssetPreviewPrimitiveFilter!.sharedMesh = sphere;
                s_AssetPreviewPrimitiveRenderer!.sharedMaterial = mat;
                var bounds = sphere.bounds.size.sqrMagnitude > 1e-6f ? sphere.bounds : new Bounds(Vector3.zero, Vector3.one);
                RenderThumbnailSceneToTarget(thumbRt, bounds, yawDeg: -25f, pitchDeg: 18f, zoom: 1.05f);
                ulong rtHandle = TextureHandles.Of(thumbRt);
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["path"] = BinVal.Str(path),
                    ["subAssetId"] = BinVal.I64(subAssetInstanceId),
                    ["kind"] = BinVal.Str("material"),
                    ["textureHandle"] = BinVal.I64(unchecked((long)rtHandle)),
                    ["width"] = BinVal.I64(thumbRt.width),
                    ["height"] = BinVal.I64(thumbRt.height),
                    ["isRenderTarget"] = BinVal.Bool(true),
                });
            }
            finally
            {
                if (s_AssetPreviewPrimitiveFilter != null && !s_AssetPreviewPrimitiveFilter.m_Destroyed)
                    s_AssetPreviewPrimitiveFilter.sharedMesh = prevPrimMesh;
                if (s_AssetPreviewPrimitiveRenderer != null && !s_AssetPreviewPrimitiveRenderer.m_Destroyed)
                    s_AssetPreviewPrimitiveRenderer.sharedMaterial = prevPrimMat;
                if (s_AssetPreviewPrimitiveGo != null && !s_AssetPreviewPrimitiveGo.m_Destroyed)
                    s_AssetPreviewPrimitiveGo.SetActive(prevPrimActive);
                if (s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed)
                    s_AssetPreviewObjectRoot.SetActive(prevObjActive);
            }
        }

        // 4. Mesh / Prefab / Model: temporary sanitized 3D render into isolated thumbnail RT.
        if (target is GameObject || target is Mesh)
        {
            EnsureAssetPreviewScene(Math.Max(size, 64), Math.Max(size, 64));
            bool prevObjActive = s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed && s_AssetPreviewObjectRoot.activeSelf;
            bool prevPrimActive = s_AssetPreviewPrimitiveGo != null && !s_AssetPreviewPrimitiveGo.m_Destroyed && s_AssetPreviewPrimitiveGo.activeSelf;
            GameObject? tempRoot = null;
            try
            {
                if (s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed)
                    s_AssetPreviewObjectRoot.SetActive(false);
                if (s_AssetPreviewPrimitiveGo != null && !s_AssetPreviewPrimitiveGo.m_Destroyed)
                    s_AssetPreviewPrimitiveGo.SetActive(false);

                if (target is GameObject assetGo)
                {
                    var holder = new GameObject("__UnboundThumbHolder");
                    holder.SetActive(false);
                    SceneManager.MoveGameObjectToScene(holder, s_AssetPreviewScene);
                    try
                    {
                        var inst = Object.Instantiate(assetGo, holder.transform);
                        inst.name = "__UnboundThumbObject";
                        SanitizePreviewHierarchy(inst);
                        inst.SetActive(false);
                        inst.transform.SetParent(null, worldPositionStays: false);
                        SetHideFlagsRecursive(inst, HideFlags.HideAndDontSave);
                        SceneManager.MoveGameObjectToScene(inst, s_AssetPreviewScene);
                        inst.SetActive(true);
                        tempRoot = inst;
                    }
                    finally
                    {
                        try { Object.DestroyImmediate(holder); } catch { }
                    }
                }
                else if (target is Mesh assetMesh)
                {
                    var meshGo = new GameObject("__UnboundThumbMesh") { hideFlags = HideFlags.HideAndDontSave };
                    SceneManager.MoveGameObjectToScene(meshGo, s_AssetPreviewScene);
                    var mf = meshGo.AddComponent<MeshFilter>();
                    mf.sharedMesh = assetMesh;
                    var mr = meshGo.AddComponent<MeshRenderer>();
                    if (s_AssetPreviewDefaultMaterial == null || s_AssetPreviewDefaultMaterial.m_Destroyed)
                    {
                        var defaultShader = Shader.Find("Standard") ?? Shader.Find("Diffuse") ?? Shader.Find("Unlit/Color");
                        if (defaultShader != null)
                            s_AssetPreviewDefaultMaterial = new Material(defaultShader) { hideFlags = HideFlags.HideAndDontSave };
                    }
                    if (s_AssetPreviewDefaultMaterial != null)
                        mr.sharedMaterial = s_AssetPreviewDefaultMaterial;
                    tempRoot = meshGo;
                }

                if (tempRoot == null || tempRoot.m_Destroyed)
                    return MakeIconThumbnailResponse(path, subAssetInstanceId);

                var renderers = tempRoot.GetComponentsInChildren<Renderer>(includeInactive: false);
                if (renderers.Length == 0)
                    return MakeIconThumbnailResponse(path, subAssetInstanceId);

                ComputeHierarchyMeshStats(tempRoot, out var bounds, out int verts, out _, out _);
                if (verts == 0 && tempRoot.GetComponentsInChildren<SpriteRenderer>(includeInactive: false).Length == 0)
                    return MakeIconThumbnailResponse(path, subAssetInstanceId);

                var thumbRt = AcquireThumbnailRenderTarget(size);
                RenderThumbnailSceneToTarget(thumbRt, bounds, yawDeg: -30f, pitchDeg: 20f, zoom: 1.05f);
                ulong rtHandle = TextureHandles.Of(thumbRt);
                string kind = target is Mesh ? "mesh"
                    : path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ? "prefab" : "model";
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["path"] = BinVal.Str(path),
                    ["subAssetId"] = BinVal.I64(subAssetInstanceId),
                    ["kind"] = BinVal.Str(kind),
                    ["textureHandle"] = BinVal.I64(unchecked((long)rtHandle)),
                    ["width"] = BinVal.I64(thumbRt.width),
                    ["height"] = BinVal.I64(thumbRt.height),
                    ["isRenderTarget"] = BinVal.Bool(true),
                });
            }
            finally
            {
                if (tempRoot != null && !tempRoot.m_Destroyed)
                {
                    try { Object.DestroyImmediate(tempRoot); } catch { }
                }
                if (s_AssetPreviewPrimitiveGo != null && !s_AssetPreviewPrimitiveGo.m_Destroyed)
                    s_AssetPreviewPrimitiveGo.SetActive(prevPrimActive);
                if (s_AssetPreviewObjectRoot != null && !s_AssetPreviewObjectRoot.m_Destroyed)
                    s_AssetPreviewObjectRoot.SetActive(prevObjActive);
            }
        }

        return MakeIconThumbnailResponse(path, subAssetInstanceId);
    }

    static long EstimateTextureMemoryBytes(int w, int h, int mipCount, TextureFormat fmt)
    {
        double bpp = fmt switch
        {
            TextureFormat.Alpha8 or TextureFormat.R8 => 1.0,
            TextureFormat.RGB24 => 3.0,
            TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.BGRA32 => 4.0,
            TextureFormat.RGBAHalf => 8.0,
            TextureFormat.RGBAFloat => 16.0,
            TextureFormat.DXT1 or TextureFormat.BC4 or TextureFormat.ETC_RGB4 or TextureFormat.ETC2_RGB => 0.5,
            TextureFormat.DXT5 or TextureFormat.BC5 or TextureFormat.BC6H or TextureFormat.BC7 or TextureFormat.ETC2_RGBA8 or TextureFormat.ASTC_4x4 => 1.0,
            _ => 4.0,
        };
        double baseBytes = Math.Max(1, w) * (double)Math.Max(1, h) * bpp;
        if (mipCount > 1) baseBytes *= 1.333333;
        return (long)Math.Round(baseBytes);
    }

    // ── Audio Preview Waveform & Playback ─────────────────────────────────────────────────────

    static BinVal OpAudioPreviewWaveform(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ValidateGuiReadPath(ReadUtf8(req, ref pos), "assetPath");
        int binCount = Math.Clamp(ReadI32(req, ref pos), 32, 512);

        if (AssetDatabase.LoadMainAssetAtPath(path) is not AudioClip clip || clip.m_Destroyed)
            throw new GuiOpError("not_found", $"AudioClip asset '{path}' not found.");

        int totalFrames = Math.Max(0, clip.samples);
        int channels = Math.Max(1, clip.channels);
        int freq = Math.Max(1, clip.frequency);
        float duration = clip.length;
        long fileSize = 0;
        try
        {
            string full = ResolveProjectAbsolutePath(path);
            if (File.Exists(full)) fileSize = new FileInfo(full).Length;
        }
        catch { }

        var mins = new List<BinVal>(binCount);
        var maxs = new List<BinVal>(binCount);

        clip.EnsureNativeSamplesLoaded();
        bool haveSamples = false;
        if (totalFrames > 0 && clip.m_Handle != 0)
        {
            // Read in bounded chunks so long clips never allocate huge managed arrays.
            const int ChunkFrames = 4096;
            float[] buf = new float[Math.Min(totalFrames, ChunkFrames) * channels];
            float[] binMin = new float[binCount];
            float[] binMax = new float[binCount];
            Array.Fill(binMin, 0f);
            Array.Fill(binMax, 0f);
            bool[] binInit = new bool[binCount];

            int frameOffset = 0;
            while (frameOffset < totalFrames)
            {
                int take = Math.Min(ChunkFrames, totalFrames - frameOffset);
                var span = buf.AsSpan(0, take * channels);
                if (!AudioBackend.Current.ClipData(clip.m_Handle, frameOffset, span, write: false))
                    break;
                haveSamples = true;
                for (int f = 0; f < take; f++)
                {
                    int globalFrame = frameOffset + f;
                    int b = (int)((long)globalFrame * binCount / totalFrames);
                    if (b >= binCount) b = binCount - 1;

                    float sample = 0f;
                    int baseIdx = f * channels;
                    for (int ch = 0; ch < channels; ch++)
                        sample += span[baseIdx + ch];
                    sample /= channels;

                    if (!binInit[b])
                    {
                        binMin[b] = sample;
                        binMax[b] = sample;
                        binInit[b] = true;
                    }
                    else
                    {
                        if (sample < binMin[b]) binMin[b] = sample;
                        if (sample > binMax[b]) binMax[b] = sample;
                    }
                }
                frameOffset += take;
            }

            if (haveSamples)
            {
                for (int i = 0; i < binCount; i++)
                {
                    mins.Add(BinVal.F64(Math.Clamp(binMin[i], -1f, 1f)));
                    maxs.Add(BinVal.F64(Math.Clamp(binMax[i], -1f, 1f)));
                }
            }
        }

        if (!haveSamples)
        {
            for (int i = 0; i < binCount; i++)
            {
                mins.Add(BinVal.F64(0.0));
                maxs.Add(BinVal.F64(0.0));
            }
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["path"] = BinVal.Str(path),
            ["duration"] = BinVal.F64(duration),
            ["channels"] = BinVal.I64(channels),
            ["frequency"] = BinVal.I64(freq),
            ["samples"] = BinVal.I64(totalFrames),
            ["loadType"] = BinVal.Str(clip.loadType.ToString()),
            ["fileSizeBytes"] = BinVal.I64(fileSize),
            ["mins"] = BinVal.Arr(mins),
            ["maxs"] = BinVal.Arr(maxs),
        });
    }

    static void SanitizePreviewHierarchy(GameObject root)
    {
        // Strip MonoBehaviours while the preview hierarchy is still under the inactive holder
        // so Lifecycle.Activate never invokes Awake/OnEnable (even in Play Mode or [ExecuteAlways]),
        // and because they were never awakened, OnDestroy is not called either.
        var monoBehaviours = root.GetComponentsInChildren<MonoBehaviour>(true);
        for (int i = 0; i < monoBehaviours.Length; i++)
        {
            if (monoBehaviours[i] != null && !monoBehaviours[i].m_Destroyed)
                Object.DestroyImmediate(monoBehaviours[i]);
        }

        var behaviours = root.GetComponentsInChildren<Behaviour>(true);
        for (int i = 0; i < behaviours.Length; i++)
        {
            if (behaviours[i] != null && !behaviours[i].m_Destroyed)
                behaviours[i].enabled = false;
        }

        var colliders = root.GetComponentsInChildren<Collider>(true);
        for (int i = 0; i < colliders.Length; i++)
            colliders[i].enabled = false;

        var colliders2D = root.GetComponentsInChildren<Collider2D>(true);
        for (int i = 0; i < colliders2D.Length; i++)
            colliders2D[i].enabled = false;

        var rigidbodies = root.GetComponentsInChildren<Rigidbody>(true);
        for (int i = 0; i < rigidbodies.Length; i++)
        {
            rigidbodies[i].isKinematic = true;
            rigidbodies[i].detectCollisions = false;
        }

        var rigidbodies2D = root.GetComponentsInChildren<Rigidbody2D>(true);
        for (int i = 0; i < rigidbodies2D.Length; i++)
            rigidbodies2D[i].simulated = false;

        var articulations = root.GetComponentsInChildren<ArticulationBody>(true);
        for (int i = 0; i < articulations.Length; i++)
            articulations[i].enabled = false;

        var particles = root.GetComponentsInChildren<ParticleSystem>(true);
        for (int i = 0; i < particles.Length; i++)
            particles[i].Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
    }

    static BinVal OpAudioPreviewPlayStop(ReadOnlySpan<byte> req, ref int pos)
    {
        ResetAudioPreviewIfStale();
        // action: 0 = Query, 1 = Play, 2 = Stop, 3 = ToggleLoop, 4 = Pause/Resume
        byte action = ReadU8(req, ref pos);
        string? path = ReadOptStr(req, ref pos);
        bool loopArg = ReadU8(req, ref pos) != 0;

        var backend = AudioBackend.Current;
        if (action == 2) // Stop
        {
            StopAudioPreview();
        }
        else if (action == 3) // Set loop
        {
            s_AudioPreviewLoop = loopArg;
            if (s_AudioPreviewVoiceHandle != 0 && s_AudioPreviewClip != null)
                PushAudioPreviewPacket(s_AudioPreviewClip, s_AudioPreviewLoop);
        }
        else if (action == 4) // Pause / Resume
        {
            if (s_AudioPreviewPlaying && s_AudioPreviewVoiceHandle != 0)
            {
                if (!s_AudioPreviewPaused)
                {
                    s_AudioPreviewPauseOffset = CurrentAudioPreviewTime();
                    backend.Command(s_AudioPreviewVoiceHandle, new AudioSourceCommand { Kind = AudioCommandKind.Pause });
                    s_AudioPreviewPaused = true;
                }
                else
                {
                    s_AudioPreviewStartedDsp = backend.DspTime - s_AudioPreviewPauseOffset;
                    backend.Command(s_AudioPreviewVoiceHandle, new AudioSourceCommand { Kind = AudioCommandKind.UnPause });
                    s_AudioPreviewPaused = false;
                }
            }
        }
        else if (action == 1 && !string.IsNullOrEmpty(path)) // Play
        {
            string validPath = ValidateGuiReadPath(path, "assetPath");
            if (AssetDatabase.LoadMainAssetAtPath(validPath) is not AudioClip clip || clip.m_Destroyed)
                throw new GuiOpError("not_found", $"AudioClip asset '{validPath}' not found.");

            clip.EnsureNativeSamplesLoaded();
            if (clip.m_Handle == 0 || clip.length <= 0f)
            {
                StopAudioPreview();
                s_AudioPreviewClipPath = validPath;
                s_AudioPreviewClip = clip;
                s_AudioPreviewLoop = loopArg;
            }
            else
            {
                if (s_AudioPreviewVoiceHandle == 0)
                    s_AudioPreviewVoiceHandle = AudioBackend.NextHandle();

                s_AudioPreviewClipPath = validPath;
                s_AudioPreviewClip = clip;
                s_AudioPreviewLoop = loopArg;
                PushAudioPreviewPacket(clip, s_AudioPreviewLoop);
                backend.Command(s_AudioPreviewVoiceHandle, new AudioSourceCommand
                {
                    Kind = AudioCommandKind.Play,
                    Clip = clip.m_Handle,
                    Time = 0.0,
                    VolumeScale = 1f,
                });
                s_AudioPreviewPlaying = true;
                s_AudioPreviewPaused = false;
                s_AudioPreviewStartedDsp = backend.DspTime;
                s_AudioPreviewPauseOffset = 0f;
            }
        }

        // Auto-stop tracking once non-looping clip reaches end.
        float duration = s_AudioPreviewClip != null && !s_AudioPreviewClip.m_Destroyed ? s_AudioPreviewClip.length : 0f;
        float curTime = CurrentAudioPreviewTime();
        if (s_AudioPreviewPlaying && !s_AudioPreviewPaused && !s_AudioPreviewLoop && duration > 0f && curTime >= duration)
        {
            s_AudioPreviewPlaying = false;
            curTime = 0f;
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["path"] = BinVal.Str(s_AudioPreviewClipPath ?? ""),
            ["isPlaying"] = BinVal.Bool(s_AudioPreviewPlaying && !s_AudioPreviewPaused),
            ["isPaused"] = BinVal.Bool(s_AudioPreviewPaused),
            ["loop"] = BinVal.Bool(s_AudioPreviewLoop),
            ["time"] = BinVal.F64(curTime),
            ["duration"] = BinVal.F64(duration),
        });
    }

    static float CurrentAudioPreviewTime()
    {
        if (!s_AudioPreviewPlaying || s_AudioPreviewClip == null || s_AudioPreviewClip.m_Destroyed)
            return 0f;
        if (s_AudioPreviewPaused)
            return s_AudioPreviewPauseOffset;
        float dur = MathF.Max(0.001f, s_AudioPreviewClip.length);
        float elapsed = (float)Math.Max(0.0, AudioBackend.Current.DspTime - s_AudioPreviewStartedDsp);
        return s_AudioPreviewLoop ? (elapsed % dur) : Math.Min(elapsed, dur);
    }

    static void PushAudioPreviewPacket(AudioClip clip, bool loop)
    {
        uint flags = AudioSourceFlags.IgnoreListenerPause
            | AudioSourceFlags.IgnoreListenerVolume
            | AudioSourceFlags.BypassEffects
            | AudioSourceFlags.BypassListenerEffects
            | AudioSourceFlags.BypassReverbZones;
        if (loop) flags |= AudioSourceFlags.Loop;
        var packet = new AudioSourcePacket
        {
            Clip = clip.m_Handle,
            Volume = 1f,
            Pitch = 1f,
            PanStereo = 0f,
            SpatialBlend = 0f,
            MinDistance = 1f,
            MaxDistance = 500f,
            ReverbZoneMix = 0f,
            Priority = 0,
            Flags = flags,
            ListenerForward = Vector3.forward,
            ListenerUp = Vector3.up,
            SourceMatrix = Matrix4x4.identity,
        };
        AudioBackend.Current.UpdateSource(s_AudioPreviewVoiceHandle, ref packet);
    }

    static void StopAudioPreview()
    {
        if (s_AudioPreviewVoiceHandle != 0)
        {
            try
            {
                AudioBackend.Current.Command(s_AudioPreviewVoiceHandle, new AudioSourceCommand { Kind = AudioCommandKind.Stop });
            }
            catch { }
        }
        s_AudioPreviewPlaying = false;
        s_AudioPreviewPaused = false;
        s_AudioPreviewPauseOffset = 0f;
    }
}
