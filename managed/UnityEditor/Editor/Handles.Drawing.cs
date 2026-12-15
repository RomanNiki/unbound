using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityEditor
{
    /// <summary>
    /// The Handles drawing helpers. Unity's draw only in a repaint and read the current event first,
    /// so outside OnGUI they throw NullReferenceException and in other events they do nothing
    /// (measured: tests/projects/editorwindowgui handles.*, also with null, empty and short point
    /// and color arrays). On measured 6000.0 with the native renderer ready, each helper renders
    /// through Unity's built-in handle shaders (Hidden/Handles Lines, Hidden/Handles Dotted Lines,
    /// Hidden/Handles Circular Arc, Hidden/Handles Shaded); on unmeasured releases or without a
    /// renderer it reports itself ignored.
    /// </summary>
    public sealed partial class Handles
    {
        const int kDiscSegments = 60;
        const int kArcSides = 8;
        const int kBezierSegments = 40;
        const float kMiterMaxScale = 600f;
        const float kMiterBevelRatio = 2.4f;
        static readonly Color s_LineTransparency = new Color(1f, 1f, 1f, 0.75f);

        static readonly int s_HandlesMatrixId = Shader.PropertyToID("_HandlesMatrix");
        static readonly int s_ArcCenterRadiusId = Shader.PropertyToID("_ArcCenterRadius");
        static readonly int s_ArcNormalAngleId = Shader.PropertyToID("_ArcNormalAngle");
        static readonly int s_ArcFromCountId = Shader.PropertyToID("_ArcFromCount");
        static readonly int s_ArcThicknessSidesId = Shader.PropertyToID("_ArcThicknessSides");
        static readonly int s_ColorId = Shader.PropertyToID("_Color");
        static readonly int s_UseGUIClipId = Shader.PropertyToID("_UseGUIClip");
        static readonly int s_HandleZTestId = Shader.PropertyToID("_HandleZTest");
        static readonly int s_HandleColorId = Shader.PropertyToID("_HandleColor");
        static readonly int s_HandleSizeId = Shader.PropertyToID("_HandleSize");
        static readonly int s_ObjectToWorldId = Shader.PropertyToID("_ObjectToWorld");
        static readonly int s_MainTexId = Shader.PropertyToID("_MainTex");

        static readonly Vector3[] s_DiscPoints = new Vector3[kDiscSegments];
        static readonly Vector3[] s_BezierPoints = new Vector3[kBezierSegments];
        static readonly Vector3[] s_CubeCorners = new Vector3[8];
        static readonly Vector3[] s_RectVerts = new Vector3[4];
        static readonly Vector3[] s_RectCapPoints = new Vector3[5];
        static readonly List<Vector3> s_AaScreenPoints = new List<Vector3>(64);
        static readonly List<Vector3> s_AaInnerPoints = new List<Vector3>(64);
        static readonly List<Vector3> s_AaStripVerts = new List<Vector3>(128);
        static readonly List<Vector2> s_AaStripUvs = new List<Vector2>(128);
        static readonly List<Color> s_AaStripColors = new List<Color>(128);
        static Texture2D s_AaLineTexture;

        static Texture2D GetAaLineTexture()
        {
            if (s_AaLineTexture != null) return s_AaLineTexture;
            // 1x4 bilinear clamp texture matching Unity 6000.0.71f1 (tests/projects/handlesvisual):
            // texel 0 = transparent, texel 1 = opaque, texels 2-3 = transparent.
            s_AaLineTexture = new Texture2D(1, 4, TextureFormat.RGBA32, false)
            {
                name = "HandlesAALineTex",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            s_AaLineTexture.SetPixels32(new[]
            {
                new Color32(255, 255, 255, 0),
                new Color32(255, 255, 255, 255),
                new Color32(255, 255, 255, 0),
                new Color32(255, 255, 255, 0),
            });
            s_AaLineTexture.Apply(false, true);
            return s_AaLineTexture;
        }

        static float ThicknessToPixels(float thickness)
        {
            float halfThicknessPixels = thickness * EditorGUIUtility.pixelsPerPoint * 0.5f;
            return halfThicknessPixels < 0.9f ? 0f : halfThicknessPixels;
        }

        static bool CanDraw(string diagnosticKey)
        {
            if (Event.current.type != EventType.Repaint) return false;
            if (!Compat.EditorHandlesVisualMeasured || !Native.IsReady)
            {
                Stubs.Ignored(diagnosticKey, "draws nothing (Unbound draws no handles)");
                return false;
            }
            if (Camera.current == null)
            {
                Stubs.Ignored(diagnosticKey + ".2D", "draws nothing without a Camera.current (2D handle drawing is not measured)");
                return false;
            }
            if (EditorGUIUtility.pixelsPerPoint != 1f)
                Stubs.Ignored(diagnosticKey + ".PixelsPerPoint", diagnosticKey + " with EditorGUIUtility.pixelsPerPoint != 1 is not measured");
            return true;
        }

        internal static void DrawLineImpl(Vector3 p1, Vector3 p2, float thickness)
        {
            if (EditorGuiStream.IsRecording && Camera.current == null && RenderTexture.active == null && Event.current != null && Event.current.type == EventType.Repaint)
            {
                var hm = matrix;
                Vector3 a = hm.MultiplyPoint3x4(p1);
                Vector3 b = hm.MultiplyPoint3x4(p2);
                EditorGuiStream.RecordLines(new[] { a.x, a.y, b.x, b.y }, color, thickness > 0f ? thickness : 1f, isStrip: false);
                return;
            }
            if (!CanDraw("Handles." + nameof(DrawLine))) return;
            float halfPx = ThicknessToPixels(thickness);
            if (halfPx > 0f && HandleUtility.handleArcMaterial is { } arcMat)
            {
                DrawThickLine(arcMat, p1, p2, halfPx);
                return;
            }
            if (!HandleUtility.TryApplyWireMaterial(zTest)) return;
            var m = matrix;
            GL.Begin(GL.LINES);
            GL.Color(color * s_LineTransparency);
            GL.Vertex(m.MultiplyPoint3x4(p1));
            GL.Vertex(m.MultiplyPoint3x4(p2));
            GL.End();
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void DrawLine(Vector3 p1, Vector3 p2, bool dottedLine)
        {
            if (!Compat.EditorHandlesVisualMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Handles.DrawLine");
                return;
            }
            if (!CanDraw("Handles." + nameof(DrawLine))) return;
            bool ok = dottedLine
                ? HandleUtility.TryApplyDottedWireMaterial(zTest)
                : HandleUtility.TryApplyWireMaterial(zTest);
            if (!ok) return;
            var m = matrix;
            GL.Begin(GL.LINES);
            GL.Color(color * s_LineTransparency);
            GL.Vertex(m.MultiplyPoint3x4(p1));
            GL.Vertex(m.MultiplyPoint3x4(p2));
            GL.End();
        }

        static void DrawThickLine(Material mat, Vector3 p1, Vector3 p2, float halfThicknessPixels)
        {
            var ib = HandleUtility.GetArcIndexBuffer(kDiscSegments, kArcSides);
            if (ib == null) return;
            mat.SetMatrix(s_HandlesMatrixId, matrix);
            mat.SetVector(s_ArcCenterRadiusId, new Vector4(p1.x, p1.y, p1.z, 0f));
            mat.SetVector(s_ArcFromCountId, new Vector4(p2.x, p2.y, p2.z, 0f));
            mat.SetVector(s_ArcThicknessSidesId, new Vector4(halfThicknessPixels, kArcSides, 0f, 0f));
            mat.SetColor(s_ColorId, color * s_LineTransparency);
            mat.SetFloat(s_UseGUIClipId, Camera.current != null ? 0f : 1f);
            mat.SetFloat(s_HandleZTestId, (float)zTest);
            mat.SetPass(1);
            Graphics.DrawProceduralNow(MeshTopology.Triangles, ib, kArcSides * 6);
        }

        static void DrawArcShader(Vector3 center, Vector3 normal, Vector3 from, float angleDeg, float radius, float thickness)
        {
            var mat = HandleUtility.handleArcMaterial;
            if (mat == null) return;
            float angleRad = angleDeg * Mathf.Deg2Rad;
            float halfPx = ThicknessToPixels(thickness);
            mat.SetMatrix(s_HandlesMatrixId, matrix);
            mat.SetVector(s_ArcCenterRadiusId, new Vector4(center.x, center.y, center.z, radius));
            mat.SetVector(s_ArcNormalAngleId, new Vector4(normal.x, normal.y, normal.z, angleRad));
            mat.SetVector(s_ArcFromCountId, new Vector4(from.x, from.y, from.z, kDiscSegments));
            mat.SetVector(s_ArcThicknessSidesId, new Vector4(halfPx, kArcSides, 0f, 0f));
            mat.SetColor(s_ColorId, color * s_LineTransparency);
            mat.SetFloat(s_UseGUIClipId, Camera.current != null ? 0f : 1f);
            mat.SetFloat(s_HandleZTestId, (float)zTest);
            mat.SetPass(0);
            if (halfPx > 0f)
            {
                var ib = HandleUtility.GetArcIndexBuffer(kDiscSegments, kArcSides);
                if (ib != null) Graphics.DrawProceduralNow(MeshTopology.Triangles, ib, ib.count);
            }
            else
            {
                Graphics.DrawProceduralNow(MeshTopology.LineStrip, kDiscSegments);
            }
        }

        static Vector3 DiscStartDirection(Vector3 normal)
        {
            Vector3 from = Vector3.Cross(normal, Vector3.up);
            if (from.sqrMagnitude < 0.001f) from = Vector3.Cross(normal, Vector3.right);
            return from;
        }

        public static void DrawAAPolyLine(params Vector3[] points) => DrawAAPolyLineInternal(null, 2f, points, null, points?.Length ?? 0, new Color(1f, 1f, 1f, 0.75f));
        public static void DrawAAPolyLine(float width, params Vector3[] points) => DrawAAPolyLineInternal(null, width, points, null, points?.Length ?? 0, new Color(1f, 1f, 1f, 0.75f));
        // Unity's reads the texture's height for the width first, in every event.
        public static void DrawAAPolyLine(Texture2D lineTex, params Vector3[] points)
        {
            float width = lineTex.height / 2;
            DrawAAPolyLineInternal(lineTex, width, points, null, points?.Length ?? 0, new Color(1f, 1f, 1f, 0.99f));
        }
        public static void DrawAAPolyLine(float width, int actualNumberOfPoints, params Vector3[] points) =>
            DrawAAPolyLineInternal(null, width, points, null, actualNumberOfPoints, new Color(1f, 1f, 1f, 0.75f));
        public static void DrawAAPolyLine(Texture2D lineTex, float width, params Vector3[] points) =>
            DrawAAPolyLineInternal(lineTex, width, points, null, points?.Length ?? 0, new Color(1f, 1f, 1f, 0.99f));
        public static void DrawAAPolyLine(Color[] colors, Vector3[] points) =>
            DrawAAPolyLineInternal(null, 2f, points, colors, points?.Length ?? 0, new Color(1f, 1f, 1f, 0.75f));
        public static void DrawAAPolyLine(float width, Color[] colors, Vector3[] points) =>
            DrawAAPolyLineInternal(null, width, points, colors, points?.Length ?? 0, new Color(1f, 1f, 1f, 0.75f));

        static void ProjectPointsToScreen(Camera cam, Matrix4x4 m, Vector3[] points, int count, List<Vector3> dest)
        {
            dest.Clear();
            for (int i = 0; i < count; i++)
            {
                Vector3 wp = m.MultiplyPoint3x4(points[i]);
                dest.Add(cam != null ? cam.WorldToScreenPoint(wp) : wp);
            }
        }

        static Vector3 UnprojectFromScreen(Camera cam, Vector3 screenPt) =>
            cam != null ? cam.ScreenToWorldPoint(screenPt) : screenPt;

        static void EmitTriangleStrip(List<Vector3> verts, List<Vector2> uvs, List<Color> colors, Color uniformColor)
        {
            int count = verts.Count;
            if (count < 3) return;
            bool hasPerVertColor = colors != null && colors.Count == count;
            GL.Begin(GL.TRIANGLES);
            if (!hasPerVertColor) GL.Color(uniformColor);
            for (int i = 0; i < count - 2; i++)
            {
                int i0 = i;
                int i1 = (i & 1) == 0 ? i + 1 : i + 2;
                int i2 = (i & 1) == 0 ? i + 2 : i + 1;
                if (hasPerVertColor) GL.Color(colors[i0]);
                GL.TexCoord2(uvs[i0].x, uvs[i0].y); GL.Vertex(verts[i0]);
                if (hasPerVertColor) GL.Color(colors[i1]);
                GL.TexCoord2(uvs[i1].x, uvs[i1].y); GL.Vertex(verts[i1]);
                if (hasPerVertColor) GL.Color(colors[i2]);
                GL.TexCoord2(uvs[i2].x, uvs[i2].y); GL.Vertex(verts[i2]);
            }
            GL.End();
        }

        internal static bool ValidateAAPolyLineInputs(Vector3[] points, Color[] colors, int count, out int n)
        {
            n = 0;
            if (points == null) return false;
            n = count == -1 ? points.Length : Math.Min(count, points.Length);
            if (n < 2) return false;
            if (colors != null && colors.Length < n)
            {
                Debug.LogError("Colors array must be of equal of greater length to points array.");
                return false;
            }
            return true;
        }

        internal static Vector2 ComputeMiterOffset(Vector2 n0, bool has0, Vector2 n1, bool has1, float halfWidth, out bool bevel)
        {
            if (!has0 && !has1)
            {
                bevel = false;
                return Vector2.zero;
            }
            if (!has0)
            {
                bevel = false;
                return n1 * halfWidth;
            }
            if (!has1)
            {
                bevel = false;
                return n0 * halfWidth;
            }
            Vector2 miter = 0.5f * (n0 + n1);
            float lenSq = miter.sqrMagnitude;
            bevel = 1f > lenSq * kMiterBevelRatio * kMiterBevelRatio;
            if (lenSq > 0f)
                miter *= Mathf.Min(1f / lenSq, kMiterMaxScale);
            return miter * halfWidth;
        }

        static void DrawAAPolyLineInternal(Texture2D lineTex, float width, Vector3[] points, Color[] colors, int count, Color defaultColor)
        {
            if (EditorGuiStream.IsRecording && Camera.current == null && RenderTexture.active == null && Event.current != null && Event.current.type == EventType.Repaint)
            {
                if (!ValidateAAPolyLineInputs(points, colors, count, out int rn)) return;
                var hm = matrix;
                var xy = new float[rn * 2];
                for (int i = 0; i < rn; i++)
                {
                    Vector3 pt = hm.MultiplyPoint3x4(points[i]);
                    xy[i * 2] = pt.x;
                    xy[i * 2 + 1] = pt.y;
                }
                Color c = colors != null && colors.Length > 0 ? colors[0] : (color * defaultColor);
                EditorGuiStream.RecordLines(xy, c, width > 0f ? width : 1.5f, isStrip: true);
                return;
            }
            if (!CanDraw("Handles." + nameof(DrawAAPolyLine))) return;
            if (!ValidateAAPolyLineInputs(points, colors, count, out int n)) return;
            if (lineTex != null)
                Stubs.Ignored("Handles.DrawAAPolyLine.Texture2D", "custom line texture in Handles.DrawAAPolyLine is not measured");
            var mat = HandleUtility.GetWireMaterial(zTest);
            if (mat == null) return;
            var prevTex = mat.GetTexture(s_MainTexId);
            Texture2D tex = lineTex != null ? lineTex : GetAaLineTexture();
            mat.SetTexture(s_MainTexId, tex);
            mat.SetPass(0);

            float texelW = 1f / Math.Max(1, tex.width);
            float texelH = 1f / Math.Max(1, tex.height);
            float u = 0.5f * texelW;
            float v0 = 0.5f * texelH;
            float v1 = lineTex != null ? 1f - v0 : 2.5f * texelH;
            float halfW = width * 0.5f * EditorGUIUtility.pixelsPerPoint;

            var cam = Camera.current;
            try
            {
                ProjectPointsToScreen(cam, matrix, points, n, s_AaScreenPoints);
                bool ortho = cam != null && cam.orthographic;
                if (!ortho)
                {
                    for (int i = 0; i < n; i++)
                        if (s_AaScreenPoints[i].z <= 0f) return;
                }
                s_AaStripVerts.Clear();
                s_AaStripUvs.Clear();
                s_AaStripColors.Clear();
                bool usePerVertexColor = colors != null;

                void PushPair(Vector3 pPlus, Vector3 pMinus, Color col)
                {
                    s_AaStripVerts.Add(UnprojectFromScreen(cam, pPlus));
                    s_AaStripUvs.Add(new Vector2(u, v0));
                    s_AaStripVerts.Add(UnprojectFromScreen(cam, pMinus));
                    s_AaStripUvs.Add(new Vector2(u, v1));
                    if (usePerVertexColor)
                    {
                        s_AaStripColors.Add(col);
                        s_AaStripColors.Add(col);
                    }
                }

                // Start cap
                Vector3 sp0 = s_AaScreenPoints[0];
                Vector2 dStart = new Vector2(s_AaScreenPoints[1].x - sp0.x, s_AaScreenPoints[1].y - sp0.y);
                float startLen = dStart.magnitude;
                Vector2 nStart = startLen > 0f ? new Vector2(dStart.y / startLen, -dStart.x / startLen) : Vector2.zero;
                Vector2 off0 = nStart * halfW;
                // Per-vertex colors multiply only defaultColor, ignoring Handles.color (matches Unity 6000.0.71f1, tests/projects/handlesvisual).
                Color c0 = usePerVertexColor ? colors[0] * defaultColor : default;
                PushPair(new Vector3(sp0.x + off0.x, sp0.y + off0.y, sp0.z),
                         new Vector3(sp0.x - off0.x, sp0.y - off0.y, sp0.z), c0);

                // Interior joints with screen-space miter / bevel matching Unity 6000.0.71f1
                for (int i = 1; i < n - 1; i++)
                {
                    Vector3 prev = s_AaScreenPoints[i - 1];
                    Vector3 curr = s_AaScreenPoints[i];
                    Vector3 next = s_AaScreenPoints[i + 1];
                    Vector2 d0 = new Vector2(curr.x - prev.x, curr.y - prev.y);
                    Vector2 d1 = new Vector2(next.x - curr.x, next.y - curr.y);
                    float l0 = d0.magnitude;
                    float l1 = d1.magnitude;
                    bool has0 = l0 > 0f;
                    bool has1 = l1 > 0f;
                    Vector2 p0 = has0 ? new Vector2(d0.y / l0, -d0.x / l0) : Vector2.zero;
                    Vector2 p1 = has1 ? new Vector2(d1.y / l1, -d1.x / l1) : Vector2.zero;
                    Vector2 off = ComputeMiterOffset(p0, has0, p1, has1, halfW, out bool bevel);
                    Color ci = usePerVertexColor ? colors[i] * defaultColor : default;
                    if (bevel)
                    {
                        Vector2 offA = p0 * halfW;
                        Vector2 offB = p1 * halfW;
                        PushPair(new Vector3(curr.x + offA.x, curr.y + offA.y, curr.z),
                                 new Vector3(curr.x - offA.x, curr.y - offA.y, curr.z), ci);
                        PushPair(new Vector3(curr.x + offB.x, curr.y + offB.y, curr.z),
                                 new Vector3(curr.x - offB.x, curr.y - offB.y, curr.z), ci);
                    }
                    else
                    {
                        PushPair(new Vector3(curr.x + off.x, curr.y + off.y, curr.z),
                                 new Vector3(curr.x - off.x, curr.y - off.y, curr.z), ci);
                    }
                }

                // End cap
                Vector3 spLast = s_AaScreenPoints[n - 1];
                Vector2 dEnd = new Vector2(spLast.x - s_AaScreenPoints[n - 2].x, spLast.y - s_AaScreenPoints[n - 2].y);
                float endLen = dEnd.magnitude;
                Vector2 nEnd = endLen > 0f ? new Vector2(dEnd.y / endLen, -dEnd.x / endLen) : Vector2.zero;
                Vector2 offLast = nEnd * halfW;
                Color cLast = usePerVertexColor ? colors[n - 1] * defaultColor : default;
                PushPair(new Vector3(spLast.x + offLast.x, spLast.y + offLast.y, spLast.z),
                         new Vector3(spLast.x - offLast.x, spLast.y - offLast.y, spLast.z), cLast);

                Color uniformColor = color * defaultColor;
                EmitTriangleStrip(s_AaStripVerts, s_AaStripUvs, usePerVertexColor ? s_AaStripColors : null, uniformColor);
            }
            finally
            {
                mat.SetTexture(s_MainTexId, prevTex);
            }
        }

        public static void DrawAAConvexPolygon(params Vector3[] points)
        {
            if (!CanDraw("Handles." + nameof(DrawAAConvexPolygon))) return;
            if (points == null || points.Length < 3) return;
            var mat = HandleUtility.GetWireMaterial(zTest);
            if (mat == null) return;
            var prevTex = mat.GetTexture(s_MainTexId);
            Texture2D tex = GetAaLineTexture();
            mat.SetTexture(s_MainTexId, tex);
            mat.SetPass(0);

            float texelW = 1f / Math.Max(1, tex.width);
            float texelH = 1f / Math.Max(1, tex.height);
            float u = 0.5f * texelW;
            float vOut = 0.5f * texelH;
            float vIn = 1.5f * texelH;
            float aaHalf = 0.5f * EditorGUIUtility.pixelsPerPoint;

            var cam = Camera.current;
            try
            {
                int n = points.Length;
                ProjectPointsToScreen(cam, matrix, points, n, s_AaScreenPoints);
                bool ortho = cam != null && cam.orthographic;
                if (!ortho)
                {
                    for (int i = 0; i < n; i++)
                        if (s_AaScreenPoints[i].z <= 0f) return;
                }
                // Compute signed 2D screen area so outward normals always point outside the polygon.
                float area2 = 0f;
                for (int i = 0; i < n; i++)
                {
                    Vector3 a = s_AaScreenPoints[i];
                    Vector3 b = s_AaScreenPoints[(i + 1) % n];
                    area2 += a.x * b.y - b.x * a.y;
                }
                float sign = area2 >= 0f ? 1f : -1f;

                s_AaInnerPoints.Clear();
                s_AaStripVerts.Clear();
                s_AaStripUvs.Clear();
                float maxInnerOff = aaHalf * kMiterBevelRatio;
                for (int i = 0; i < n; i++)
                {
                    Vector3 prev = s_AaScreenPoints[(i + n - 1) % n];
                    Vector3 curr = s_AaScreenPoints[i];
                    Vector3 next = s_AaScreenPoints[(i + 1) % n];
                    Vector2 d0 = new Vector2(curr.x - prev.x, curr.y - prev.y);
                    Vector2 d1 = new Vector2(next.x - curr.x, next.y - curr.y);
                    float l0 = d0.magnitude;
                    float l1 = d1.magnitude;
                    bool has0 = l0 > 0f;
                    bool has1 = l1 > 0f;
                    Vector2 n0 = has0 ? new Vector2(d0.y / l0, -d0.x / l0) * sign : Vector2.zero;
                    Vector2 n1 = has1 ? new Vector2(d1.y / l1, -d1.x / l1) * sign : Vector2.zero;
                    Vector2 off = ComputeMiterOffset(n0, has0, n1, has1, aaHalf, out bool bevel);
                    Vector2 innerOff = off;
                    if (bevel)
                    {
                        float mag = innerOff.magnitude;
                        if (mag > maxInnerOff) innerOff *= maxInnerOff / mag;
                    }
                    Vector3 innerWorld = UnprojectFromScreen(cam, new Vector3(curr.x - innerOff.x, curr.y - innerOff.y, curr.z));
                    s_AaInnerPoints.Add(innerWorld);
                    if (bevel)
                    {
                        Vector3 outA = UnprojectFromScreen(cam, new Vector3(curr.x + n0.x * aaHalf, curr.y + n0.y * aaHalf, curr.z));
                        Vector3 outB = UnprojectFromScreen(cam, new Vector3(curr.x + n1.x * aaHalf, curr.y + n1.y * aaHalf, curr.z));
                        s_AaStripVerts.Add(outA); s_AaStripUvs.Add(new Vector2(u, vOut));
                        s_AaStripVerts.Add(innerWorld); s_AaStripUvs.Add(new Vector2(u, vIn));
                        s_AaStripVerts.Add(outB); s_AaStripUvs.Add(new Vector2(u, vOut));
                        s_AaStripVerts.Add(innerWorld); s_AaStripUvs.Add(new Vector2(u, vIn));
                    }
                    else
                    {
                        Vector3 outerWorld = UnprojectFromScreen(cam, new Vector3(curr.x + off.x, curr.y + off.y, curr.z));
                        s_AaStripVerts.Add(outerWorld); s_AaStripUvs.Add(new Vector2(u, vOut));
                        s_AaStripVerts.Add(innerWorld); s_AaStripUvs.Add(new Vector2(u, vIn));
                    }
                }
                // Close perimeter strip back to vertex 0.
                s_AaStripVerts.Add(s_AaStripVerts[0]); s_AaStripUvs.Add(s_AaStripUvs[0]);
                s_AaStripVerts.Add(s_AaStripVerts[1]); s_AaStripUvs.Add(s_AaStripUvs[1]);

                Color polyColor = color;
                EmitTriangleStrip(s_AaStripVerts, s_AaStripUvs, null, polyColor);

                // Opaque interior fan.
                GL.Begin(GL.TRIANGLES);
                GL.Color(polyColor);
                GL.TexCoord2(u, vIn);
                Vector3 p0 = s_AaInnerPoints[0];
                for (int i = 1; i < n - 1; i++)
                {
                    GL.Vertex(p0);
                    GL.Vertex(s_AaInnerPoints[i]);
                    GL.Vertex(s_AaInnerPoints[i + 1]);
                }
                GL.End();
            }
            finally
            {
                mat.SetTexture(s_MainTexId, prevTex);
            }
        }

        public static void DrawPolyLine(params Vector3[] points)
        {
            if (EditorGuiStream.IsRecording && Camera.current == null && RenderTexture.active == null && Event.current != null && Event.current.type == EventType.Repaint)
            {
                if (points == null || points.Length < 2) return;
                var hm = matrix;
                var xy = new float[points.Length * 2];
                for (int i = 0; i < points.Length; i++)
                {
                    Vector3 pt = hm.MultiplyPoint3x4(points[i]);
                    xy[i * 2] = pt.x;
                    xy[i * 2 + 1] = pt.y;
                }
                EditorGuiStream.RecordLines(xy, color * s_LineTransparency, 1f, isStrip: true);
                return;
            }
            if (!CanDraw("Handles." + nameof(DrawPolyLine))) return;
            if (points == null || points.Length < 2) return;
            if (!HandleUtility.TryApplyWireMaterial(zTest)) return;
            var m = matrix;
            GL.Begin(GL.LINE_STRIP);
            GL.Color(color * s_LineTransparency);
            for (int i = 0; i < points.Length; i++)
                GL.Vertex(m.MultiplyPoint3x4(points[i]));
            GL.End();
        }

        public static void DrawLines(Vector3[] lineSegments)
        {
            if (EditorGuiStream.IsRecording && Camera.current == null && RenderTexture.active == null && Event.current != null && Event.current.type == EventType.Repaint)
            {
                if (lineSegments == null || lineSegments.Length < 2) return;
                var hm = matrix;
                int segCount = lineSegments.Length & ~1;
                var xy = new float[segCount * 2];
                for (int i = 0; i < segCount; i++)
                {
                    Vector3 pt = hm.MultiplyPoint3x4(lineSegments[i]);
                    xy[i * 2] = pt.x;
                    xy[i * 2 + 1] = pt.y;
                }
                EditorGuiStream.RecordLines(xy, color * s_LineTransparency, 1f, isStrip: false);
                return;
            }
            if (!CanDraw("Handles." + nameof(DrawLines))) return;
            if (lineSegments == null || lineSegments.Length < 2) return;
            if (!HandleUtility.TryApplyWireMaterial(zTest)) return;
            var m = matrix;
            int count = lineSegments.Length & ~1;
            GL.Begin(GL.LINES);
            GL.Color(color * s_LineTransparency);
            for (int i = 0; i < count; i++)
                GL.Vertex(m.MultiplyPoint3x4(lineSegments[i]));
            GL.End();
        }

        public static void DrawLines(Vector3[] points, int[] segmentIndices)
        {
            if (!CanDraw("Handles." + nameof(DrawLines))) return;
            if (points == null || segmentIndices == null || segmentIndices.Length < 2) return;
            if (!HandleUtility.TryApplyWireMaterial(zTest)) return;
            var m = matrix;
            int count = segmentIndices.Length & ~1;
            GL.Begin(GL.LINES);
            GL.Color(color * s_LineTransparency);
            for (int i = 0; i < count; i += 2)
            {
                int i0 = segmentIndices[i], i1 = segmentIndices[i + 1];
                if ((uint)i0 >= (uint)points.Length || (uint)i1 >= (uint)points.Length) continue;
                GL.Vertex(m.MultiplyPoint3x4(points[i0]));
                GL.Vertex(m.MultiplyPoint3x4(points[i1]));
            }
            GL.End();
        }

        static void EmitDottedSegment(Vector3 p1, Vector3 p2, float dashSize)
        {
            GL.MultiTexCoord(1, p1);
            GL.MultiTexCoord2(2, dashSize, 0f);
            GL.Vertex(p1);
            GL.MultiTexCoord(1, p1);
            GL.MultiTexCoord2(2, dashSize, 0f);
            GL.Vertex(p2);
        }

        public static void DrawDottedLine(Vector3 p1, Vector3 p2, float screenSpaceSize)
        {
            if (!CanDraw("Handles." + nameof(DrawDottedLine))) return;
            if (!HandleUtility.TryApplyDottedWireMaterial(zTest)) return;
            var m = matrix;
            float dash = screenSpaceSize * EditorGUIUtility.pixelsPerPoint;
            GL.Begin(GL.LINES);
            GL.Color(color * s_LineTransparency);
            EmitDottedSegment(m.MultiplyPoint3x4(p1), m.MultiplyPoint3x4(p2), dash);
            GL.End();
        }

        public static void DrawDottedLines(Vector3[] lineSegments, float screenSpaceSize)
        {
            if (!CanDraw("Handles." + nameof(DrawDottedLines))) return;
            if (lineSegments == null || lineSegments.Length < 2) return;
            if (!HandleUtility.TryApplyDottedWireMaterial(zTest)) return;
            var m = matrix;
            float dash = screenSpaceSize * EditorGUIUtility.pixelsPerPoint;
            int count = lineSegments.Length & ~1;
            GL.Begin(GL.LINES);
            GL.Color(color * s_LineTransparency);
            for (int i = 0; i < count; i += 2)
                EmitDottedSegment(m.MultiplyPoint3x4(lineSegments[i]), m.MultiplyPoint3x4(lineSegments[i + 1]), dash);
            GL.End();
        }

        public static void DrawDottedLines(Vector3[] points, int[] segmentIndices, float screenSpaceSize)
        {
            if (!CanDraw("Handles." + nameof(DrawDottedLines))) return;
            if (points == null || segmentIndices == null || segmentIndices.Length < 2) return;
            if (!HandleUtility.TryApplyDottedWireMaterial(zTest)) return;
            var m = matrix;
            float dash = screenSpaceSize * EditorGUIUtility.pixelsPerPoint;
            int count = segmentIndices.Length & ~1;
            GL.Begin(GL.LINES);
            GL.Color(color * s_LineTransparency);
            for (int i = 0; i < count; i += 2)
            {
                int i0 = segmentIndices[i], i1 = segmentIndices[i + 1];
                if ((uint)i0 >= (uint)points.Length || (uint)i1 >= (uint)points.Length) continue;
                EmitDottedSegment(m.MultiplyPoint3x4(points[i0]), m.MultiplyPoint3x4(points[i1]), dash);
            }
            GL.End();
        }

        public static void DrawBezier(Vector3 startPosition, Vector3 endPosition, Vector3 startTangent, Vector3 endTangent, Color color, Texture2D texture, float width)
        {
            if (!CanDraw("Handles." + nameof(DrawBezier))) return;
            FillBezierPoints(s_BezierPoints, startPosition, endPosition, startTangent, endTangent);
            DrawAAPolyLineInternal(texture, width, s_BezierPoints, null, s_BezierPoints.Length, color);
        }

        public static void DrawWireCube(Vector3 center, Vector3 size)
        {
            if (!CanDraw("Handles." + nameof(DrawWireCube))) return;
            if (!HandleUtility.TryApplyWireMaterial(zTest)) return;
            Vector3 h = size * 0.5f;
            var m = matrix;
            s_CubeCorners[0] = m.MultiplyPoint3x4(center + new Vector3(-h.x, -h.y, -h.z));
            s_CubeCorners[1] = m.MultiplyPoint3x4(center + new Vector3( h.x, -h.y, -h.z));
            s_CubeCorners[2] = m.MultiplyPoint3x4(center + new Vector3( h.x,  h.y, -h.z));
            s_CubeCorners[3] = m.MultiplyPoint3x4(center + new Vector3(-h.x,  h.y, -h.z));
            s_CubeCorners[4] = m.MultiplyPoint3x4(center + new Vector3(-h.x, -h.y,  h.z));
            s_CubeCorners[5] = m.MultiplyPoint3x4(center + new Vector3( h.x, -h.y,  h.z));
            s_CubeCorners[6] = m.MultiplyPoint3x4(center + new Vector3( h.x,  h.y,  h.z));
            s_CubeCorners[7] = m.MultiplyPoint3x4(center + new Vector3(-h.x,  h.y,  h.z));
            GL.Begin(GL.LINES);
            GL.Color(color * s_LineTransparency);
            for (int i = 0; i < 4; i++)
            {
                int next = (i + 1) & 3;
                GL.Vertex(s_CubeCorners[i]); GL.Vertex(s_CubeCorners[next]);
                GL.Vertex(s_CubeCorners[i + 4]); GL.Vertex(s_CubeCorners[next + 4]);
                GL.Vertex(s_CubeCorners[i]); GL.Vertex(s_CubeCorners[i + 4]);
            }
            GL.End();
        }

        public static void DrawWireDisc(Vector3 center, Vector3 normal, float radius) =>
            DrawWireDisc(center, normal, radius, 0f);

        public static void DrawWireDisc(Vector3 center, Vector3 normal, float radius, float thickness)
        {
            if (!CanDraw("Handles." + nameof(DrawWireDisc))) return;
            DrawArcShader(center, normal, DiscStartDirection(normal), 360f, radius, thickness);
        }

        public static void DrawWireArc(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius) =>
            DrawWireArc(center, normal, from, angle, radius, 0f);

        public static void DrawWireArc(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius, float thickness)
        {
            if (!CanDraw("Handles." + nameof(DrawWireArc))) return;
            DrawArcShader(center, normal, from, angle, radius, thickness);
        }

        public static void DrawSolidDisc(Vector3 center, Vector3 normal, float radius)
        {
            if (!CanDraw("Handles." + nameof(DrawSolidDisc))) return;
            DrawSolidArcCore(center, normal, DiscStartDirection(normal), 360f, radius);
        }

        public static void DrawSolidArc(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius)
        {
            if (!CanDraw("Handles." + nameof(DrawSolidArc))) return;
            DrawSolidArcCore(center, normal, from, angle, radius);
        }

        static void DrawSolidArcCore(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius)
        {
            if (!HandleUtility.TryApplyWireMaterial(zTest)) return;
            SetDiscSectionPoints(s_DiscPoints, center, normal, from, angle, radius);
            var m = matrix;
            Vector3 c = m.MultiplyPoint3x4(center);
            GL.Begin(GL.TRIANGLES);
            GL.Color(color);
            for (int i = 0; i < s_DiscPoints.Length - 1; i++)
            {
                Vector3 a = m.MultiplyPoint3x4(s_DiscPoints[i]);
                Vector3 b = m.MultiplyPoint3x4(s_DiscPoints[i + 1]);
                // Both windings, matching Unity's DrawSolidArc.
                GL.Vertex(c); GL.Vertex(a); GL.Vertex(b);
                GL.Vertex(c); GL.Vertex(b); GL.Vertex(a);
            }
            GL.End();
        }

        public static void DrawSolidRectangleWithOutline(Rect rectangle, Color faceColor, Color outlineColor)
        {
            if (EditorGuiStream.IsRecording && Camera.current == null && RenderTexture.active == null && Event.current != null && Event.current.type == EventType.Repaint)
            {
                var hm = matrix;
                Vector3 a = hm.MultiplyPoint3x4(new Vector3(rectangle.xMin, rectangle.yMin, 0f));
                Vector3 b = hm.MultiplyPoint3x4(new Vector3(rectangle.xMax, rectangle.yMax, 0f));
                var r = Rect.MinMaxRect(MathF.Min(a.x, b.x), MathF.Min(a.y, b.y), MathF.Max(a.x, b.x), MathF.Max(a.y, b.y));
                Color baseCol = color;
                EditorGuiStream.RecordRectFill(r, faceColor * baseCol, outlineColor * baseCol, 1f, null);
                return;
            }
            if (!CanDraw("Handles." + nameof(DrawSolidRectangleWithOutline))) return;
            s_RectVerts[0] = new Vector3(rectangle.xMin, rectangle.yMin, 0f);
            s_RectVerts[1] = new Vector3(rectangle.xMax, rectangle.yMin, 0f);
            s_RectVerts[2] = new Vector3(rectangle.xMax, rectangle.yMax, 0f);
            s_RectVerts[3] = new Vector3(rectangle.xMin, rectangle.yMax, 0f);
            DrawSolidRectangleWithOutlineCore(s_RectVerts, faceColor, outlineColor);
        }

        public static void DrawSolidRectangleWithOutline(Vector3[] verts, Color faceColor, Color outlineColor)
        {
            if (EditorGuiStream.IsRecording && Camera.current == null && RenderTexture.active == null && Event.current != null && Event.current.type == EventType.Repaint)
            {
                if (verts == null || verts.Length < 4) return;
                var hm = matrix;
                float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
                for (int i = 0; i < 4; i++)
                {
                    Vector3 v = hm.MultiplyPoint3x4(verts[i]);
                    if (v.x < minX) minX = v.x;
                    if (v.y < minY) minY = v.y;
                    if (v.x > maxX) maxX = v.x;
                    if (v.y > maxY) maxY = v.y;
                }
                Color baseCol = color;
                EditorGuiStream.RecordRectFill(Rect.MinMaxRect(minX, minY, maxX, maxY), faceColor * baseCol, outlineColor * baseCol, 1f, null);
                return;
            }
            if (!CanDraw("Handles." + nameof(DrawSolidRectangleWithOutline))) return;
            if (verts == null || verts.Length < 4) return;
            DrawSolidRectangleWithOutlineCore(verts, faceColor, outlineColor);
        }

        static void DrawSolidRectangleWithOutlineCore(Vector3[] verts, Color faceColor, Color outlineColor)
        {
            if (!HandleUtility.TryApplyWireMaterial(zTest)) return;
            var m = matrix;
            Vector3 v0 = m.MultiplyPoint3x4(verts[0]);
            Vector3 v1 = m.MultiplyPoint3x4(verts[1]);
            Vector3 v2 = m.MultiplyPoint3x4(verts[2]);
            Vector3 v3 = m.MultiplyPoint3x4(verts[3]);
            Color baseColor = color;
            if (faceColor.a > 0f)
            {
                GL.Begin(GL.TRIANGLES);
                GL.Color(faceColor * baseColor);
                GL.Vertex(v0); GL.Vertex(v1); GL.Vertex(v2);
                GL.Vertex(v0); GL.Vertex(v2); GL.Vertex(v1);
                GL.Vertex(v2); GL.Vertex(v3); GL.Vertex(v0);
                GL.Vertex(v2); GL.Vertex(v0); GL.Vertex(v3);
                GL.End();
            }
            if (outlineColor.a > 0f)
            {
                GL.Begin(GL.LINES);
                GL.Color(outlineColor * baseColor);
                GL.Vertex(v0); GL.Vertex(v1);
                GL.Vertex(v1); GL.Vertex(v2);
                GL.Vertex(v2); GL.Vertex(v3);
                GL.Vertex(v3); GL.Vertex(v0);
                GL.End();
            }
        }

        // ------------------------------------------------------------ Handle cap meshes & shaded draw

        internal static Mesh s_CubeMesh;
        internal static Mesh s_SphereMesh;
        internal static Mesh s_ConeMesh;
        internal static Mesh s_CylinderMesh;
        internal static Mesh s_QuadMesh;
        static bool s_CapMeshesLoaded;

        internal static void EnsureCapMeshes()
        {
            if (s_CapMeshesLoaded && s_CubeMesh != null) return;
            s_CapMeshesLoaded = true;
            if (EditorGUIUtility.Load("SceneView/HandlesGO.fbx") is GameObject root)
            {
                foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf.sharedMesh == null) continue;
                    switch (mf.gameObject.name)
                    {
                        case "Cube": s_CubeMesh = mf.sharedMesh; break;
                        case "Sphere": s_SphereMesh = mf.sharedMesh; break;
                        case "Cone": s_ConeMesh = mf.sharedMesh; break;
                        case "Cylinder": s_CylinderMesh = mf.sharedMesh; break;
                        case "Quad": s_QuadMesh = mf.sharedMesh; break;
                    }
                }
            }
            else
            {
                Stubs.Ignored("Handles.EnsureCapMeshes", "could not load SceneView/HandlesGO.fbx; using built-in fallback meshes");
            }
            // Fallbacks if a resource is absent.
            s_CubeMesh ??= Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            s_SphereMesh ??= Resources.GetBuiltinResource<Mesh>("New-Sphere.fbx");
            s_CylinderMesh ??= Resources.GetBuiltinResource<Mesh>("New-Cylinder.fbx");
            if (s_ConeMesh == null)
                Stubs.Ignored("Handles.ConeHandleCap", "SceneView/HandlesGO.fbx did not provide a Cone mesh");
        }

        static Color RealHandleColor =>
            color * new Color(1f, 1f, 1f, 0.5f) + (lighting ? new Color(0f, 0f, 0f, 0.5f) : Color.clear);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static Matrix4x4 StartCapDraw(Vector3 position, Quaternion rotation, float size)
        {
            if (!Compat.EditorHandlesVisualMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Handles.StartCapDraw");
                return default;
            }
            var mat = HandleUtility.handleMaterial;
            Matrix4x4 trs = matrix * Matrix4x4.TRS(position, rotation, Vector3.one);
            Color encoded = RealHandleColor;
            Shader.SetGlobalColor(s_HandleColorId, encoded);
            Shader.SetGlobalFloat(s_HandleSizeId, size);
            Shader.SetGlobalMatrix(s_ObjectToWorldId, trs);
            if (mat != null)
            {
                mat.SetFloat(s_HandleZTestId, (float)zTest);
                mat.SetPass(0);
            }
            return trs;
        }

        static bool CanDrawCap(string capName)
        {
            if (!Compat.EditorHandlesVisualMeasured || !Native.IsReady)
            {
                Stubs.Ignored("Handles." + capName, "draws nothing (Unbound draws no handles)");
                return false;
            }
            if (Camera.current == null)
            {
                Stubs.Ignored("Handles." + capName + ".2D", "draws nothing without a Camera.current (2D handle drawing is not measured)");
                return false;
            }
            return true;
        }

        internal static void DrawMeshCap(string capName, int meshKind, Vector3 position, Quaternion rotation, float size)
        {
            if (!CanDrawCap(capName)) return;
            EnsureCapMeshes();
            Mesh mesh = meshKind switch
            {
                0 => s_CubeMesh,
                1 => s_SphereMesh,
                2 => s_ConeMesh,
                3 => s_CylinderMesh,
                _ => s_QuadMesh,
            };
            if (mesh == null) return;
            Matrix4x4 trs = StartCapDraw(position, rotation, size);
            Graphics.DrawMeshNow(mesh, trs);
        }

        internal static void DrawDotCap(Vector3 position, Quaternion rotation, float size)
        {
            if (!CanDrawCap(nameof(DotHandleCap))) return;
            if (!HandleUtility.TryApplyWireMaterial(zTest)) return;
            var cam = Camera.current;
            Vector3 right = cam.transform.right * size;
            Vector3 up = cam.transform.up * size;
            Vector3 worldPos = matrix.MultiplyPoint(position);
            GL.Begin(GL.QUADS);
            GL.Color(color * new Color(1f, 1f, 1f, 0.99f));
            GL.Vertex(worldPos + right + up);
            GL.Vertex(worldPos + right - up);
            GL.Vertex(worldPos - right - up);
            GL.Vertex(worldPos - right + up);
            GL.End();
        }

        internal static void DrawRectangleCap(Vector3 position, Quaternion rotation, Vector2 size)
        {
            if (!CanDrawCap(nameof(RectangleHandleCap))) return;
            Vector3 sideways = rotation * new Vector3(size.x, 0f, 0f);
            Vector3 up = rotation * new Vector3(0f, size.y, 0f);
            s_RectCapPoints[0] = position + sideways + up;
            s_RectCapPoints[1] = position + sideways - up;
            s_RectCapPoints[2] = position - sideways - up;
            s_RectCapPoints[3] = position - sideways + up;
            s_RectCapPoints[4] = s_RectCapPoints[0];
            DrawPolyLine(s_RectCapPoints);
        }

        internal static void DrawCircleCap(Vector3 position, Quaternion rotation, float size)
        {
            if (!CanDrawCap(nameof(CircleHandleCap))) return;
            StartCapDraw(position, rotation, size);
            DrawWireDisc(position, rotation * Vector3.forward, size);
        }

        internal static void DrawArrowCap(int controlID, Vector3 position, Quaternion rotation, float size, Vector3 coneOffset)
        {
            if (!CanDrawCap(nameof(ArrowHandleCap))) return;
            Vector3 direction = rotation * Vector3.forward;
            float thickness = lineThickness;
            float coneSize = size * 0.2f;
            if (Compat.EditorHandlesManipulatorsMeasured && IsHovering(controlID, Event.current))
            {
                thickness += s_HoverExtraThickness;
                coneSize *= s_HoverExtraScale;
            }
            var cam = Camera.current;
            Vector3 viewDir = cam.transform.forward;
            bool facingAway = Vector3.Dot(viewDir, direction) < 0f;
            Vector3 conePos = position + (direction + coneOffset) * size;
            Vector3 linePos = position + (direction + coneOffset) * (size * 0.9f);
            if (facingAway)
            {
                DrawLineImpl(position, linePos, thickness);
                DrawMeshCap(nameof(ArrowHandleCap), 2, conePos, rotation, coneSize);
            }
            else
            {
                DrawMeshCap(nameof(ArrowHandleCap), 2, conePos, rotation, coneSize);
                DrawLineImpl(position, linePos, thickness);
            }
        }

        /// <summary>Labels are GUI calls: outside OnGUI they throw ArgumentException (measured:
        /// tests/projects/editorwindowgui handles.outsideGui.labelAndRepaint); Unbound draws none.</summary>
        static void DrawLabel()
        {
            if (Event.current == null) throw new ArgumentException("You can only call GUI functions from inside OnGUI.");
            if (Event.current.type == EventType.Repaint) Stubs.Ignored("Handles.Label", "draws nothing (Unbound draws no handles)");
        }

        public static void Label(Vector3 position, Texture image) => DrawLabel();
        public static void Label(Vector3 position, GUIContent content) => DrawLabel();
        public static void Label(Vector3 position, string text, GUIStyle style) => DrawLabel();
        public static void Label(Vector3 position, GUIContent content, GUIStyle style) => DrawLabel();
    }

    public sealed partial class HandleUtility
    {
        static readonly int s_HandleZTestId = Shader.PropertyToID("_HandleZTest");
        static Material s_HandleMaterial;
        static Material s_HandleArcMaterial;
        static Material s_HandleWireMaterial;
        static Material s_HandleWireMaterial2D;
        static Material s_HandleDottedWireMaterial;
        static Material s_HandleDottedWireMaterial2D;
        static readonly Dictionary<(int Segments, int Sides), GraphicsBuffer> s_ArcIndexBuffers = new Dictionary<(int, int), GraphicsBuffer>();

        static Material LoadOrCreateMaterial(ref Material cache, string resourcePath, string shaderName)
        {
            if (cache != null) return cache;
            cache = EditorGUIUtility.Load(resourcePath) as Material;
            if (cache == null)
            {
                var shader = BuiltinShaders.Internal(shaderName);
                if (shader != null)
                    cache = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }
            return cache;
        }

        public static Material handleMaterial
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            get
            {
                if (!Compat.EditorHandlesVisualMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.HandleUtility.handleMaterial");
                    return default;
                }
                return LoadOrCreateMaterial(ref s_HandleMaterial, "SceneView/Handles.mat", "Hidden/Handles Shaded");
            }
        }

        internal static Material handleArcMaterial
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            get
            {
                if (!Compat.EditorHandlesVisualMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.HandleUtility.handleArcMaterial");
                    return default;
                }
                return LoadOrCreateMaterial(ref s_HandleArcMaterial, "SceneView/CircularArc.mat", "Hidden/Handles Circular Arc");
            }
        }

        internal static Material GetWireMaterial(CompareFunction zTest)
        {
            if (Camera.current == null)
                Stubs.Ignored("HandleUtility.ApplyWireMaterial.2D", "2D handle wire material without Camera.current is not measured");
            var mat = Camera.current != null
                ? LoadOrCreateMaterial(ref s_HandleWireMaterial, "SceneView/HandleLines.mat", "Hidden/Handles Lines")
                : LoadOrCreateMaterial(ref s_HandleWireMaterial2D, "SceneView/2DHandleLines.mat", "Hidden/2D Handles Lines");
            if (mat != null) mat.SetFloat(s_HandleZTestId, (float)zTest);
            return mat;
        }

        internal static Material GetDottedWireMaterial(CompareFunction zTest)
        {
            if (Camera.current == null)
                Stubs.Ignored("HandleUtility.ApplyDottedWireMaterial.2D", "2D handle dotted wire material without Camera.current is not measured");
            var mat = Camera.current != null
                ? LoadOrCreateMaterial(ref s_HandleDottedWireMaterial, "SceneView/HandleDottedLines.mat", "Hidden/Handles Dotted Lines")
                : LoadOrCreateMaterial(ref s_HandleDottedWireMaterial2D, "SceneView/2DHandleDottedLines.mat", "Hidden/2D Handles Dotted Lines");
            if (mat != null) mat.SetFloat(s_HandleZTestId, (float)zTest);
            return mat;
        }

        internal static bool TryApplyWireMaterial(CompareFunction zTest)
        {
            var mat = GetWireMaterial(zTest);
            return mat != null && mat.SetPass(0);
        }

        internal static bool TryApplyDottedWireMaterial(CompareFunction zTest)
        {
            var mat = GetDottedWireMaterial(zTest);
            return mat != null && mat.SetPass(0);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void ApplyWireMaterial(CompareFunction zTest)
        {
            if (!Compat.EditorHandlesVisualMeasured)
            {
                Stubs.NotImplemented("UnityEditor.HandleUtility.ApplyWireMaterial");
                return;
            }
            TryApplyWireMaterial(zTest);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void ApplyWireMaterial() => ApplyWireMaterial(CompareFunction.Always);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void ApplyDottedWireMaterial(CompareFunction zTest)
        {
            if (!Compat.EditorHandlesVisualMeasured)
            {
                Stubs.NotImplemented("UnityEditor.HandleUtility.ApplyDottedWireMaterial");
                return;
            }
            TryApplyDottedWireMaterial(zTest);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void ApplyDottedWireMaterial() => ApplyDottedWireMaterial(CompareFunction.Always);

        /// <summary>Builds and caches the triangle index buffer for a torus/cylinder tube with
        /// <paramref name="segments"/> cross-sections and <paramref name="sides"/> vertices per ring
        /// (used by CircularArc.shader Passes 0 and 1).</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static GraphicsBuffer GetArcIndexBuffer(int segments, int sides)
        {
            if (!Compat.EditorHandlesVisualMeasured)
            {
                Stubs.NotImplemented("UnityEditor.HandleUtility.GetArcIndexBuffer");
                return default;
            }
            if (segments < 2 || sides < 3) return null;
            var key = (segments, sides);
            if (s_ArcIndexBuffers.TryGetValue(key, out var cached) && cached != null && cached.IsValid())
                return cached;
            int indexCount = (segments - 1) * sides * 6;
            var indices = new ushort[indexCount];
            int k = 0;
            for (int seg = 0; seg < segments - 1; seg++)
            {
                int row0 = seg * sides;
                int row1 = (seg + 1) * sides;
                for (int s = 0; s < sides; s++)
                {
                    int next = (s + 1) % sides;
                    indices[k++] = (ushort)(row0 + s);
                    indices[k++] = (ushort)(row1 + s);
                    indices[k++] = (ushort)(row0 + next);
                    indices[k++] = (ushort)(row0 + next);
                    indices[k++] = (ushort)(row1 + s);
                    indices[k++] = (ushort)(row1 + next);
                }
            }
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Index, indexCount, sizeof(ushort));
            buffer.SetData(indices);
            s_ArcIndexBuffers[key] = buffer;
            return buffer;
        }

        /// <summary>Repaints the current view; also outside OnGUI it does not throw (measured:
        /// tests/projects/editorwindowgui handles.*.labelAndRepaint).</summary>
        [Unbound.EditorFaithful("Unbound draws no editor view to repaint")]
        public static void Repaint() { }
    }
}
