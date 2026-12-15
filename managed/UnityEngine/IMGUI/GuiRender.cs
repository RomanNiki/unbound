using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// The clip stack of UnityGUI: each group (BeginGroup, scroll views, windows) clips to its rect
    /// and moves the origin of the coordinates inside it. Rects here are "absolute": GUI pixels from
    /// the top left of the screen before <see cref="GUI.matrix"/>. The current event's mouse position
    /// follows the origin, as Unity's does.
    /// </summary>
    internal sealed partial class GUIClip
    {
        struct Entry
        {
            internal Rect Rect;
            internal Rect Visible;
            internal Vector2 Offset;
        }

        static readonly List<Entry> s_Stack = new List<Entry>();
        static Matrix4x4 s_Matrix = Matrix4x4.identity;
        static Matrix4x4 s_Inverse = Matrix4x4.identity;
        // The mouse position of the event the pass started with, in window points: every clip and
        // matrix change gives the current event this position in its new coordinates, so an event
        // that replaces Event.current during the pass gets the pass's mouse position inside a clip
        // (matches the Unity 6000.0.71f1 Editor, tests/projects/imguitreeview script/*).
        static Vector2 s_WindowMouse;
        // Whether the current clip's visible rect contains the pass's mouse position. Starts false
        // before any GUI pass and is retained across End() (measured: tests/projects/defaultstate
        // CoreControl/Small/event/changed/mouseDown and tests/projects/eventtypefilter between.*).
        static bool s_Enabled;

        // A game OnGUI's root clip: GUIClip.visibleRect and topmostRect are (-10000, -10000,
        // 40000, 40000) there, so a group beyond the screen keeps its whole visible rect
        // (measured: tests/projects/imguitreeview clip/*); Unity's C# takes a top rect 40000 wide
        // for that root (EditorGUIUtility.CalcContextWidth). Drawing stays within s_DrawBounds.
        static readonly Rect k_RootClip = new Rect(-10000f, -10000f, 40000f, 40000f);
        static Rect s_DrawBounds;
        static bool s_IsContainer;

        static void RecomputeEnabled()
        {
            // At the root clip (OnGUI or IMGUIContainer) GUIClip.enabled is true even when the
            // container's worldBound does not contain the cursor (tests/projects/imguicontainer
            // mouse.down); nested clips (Depth > 1) enable only when the mouse lies inside them.
            s_Enabled = s_Stack.Count == 1
                || (s_Stack.Count > 1 && Top.Visible.Contains((Vector2)s_Inverse.MultiplyPoint(s_WindowMouse)));
        }

        /// <summary>Starts a GUI pass over the whole screen.</summary>
        internal static void Begin(Rect screen)
        {
            s_Stack.Clear();
            s_Stack.Add(new Entry { Rect = k_RootClip, Visible = k_RootClip, Offset = Vector2.zero });
            s_DrawBounds = screen;
            s_IsContainer = false;
            s_Matrix = Matrix4x4.identity;
            s_Inverse = Matrix4x4.identity;
            s_WindowMouse = Event.current != null ? Event.current.mousePosition : default;
            RecomputeEnabled();
        }

        /// <summary>Ends a GUI pass: no clips, as before any pass, so GUI functions called between
        /// passes throw as outside OnGUI (measured: tests/projects/guioutside between.*, the same
        /// answers as before the first OnGUI). <see cref="s_Enabled"/> is preserved so post-OnGUI
        /// event filtering matches Unity 6000.0 (tests/projects/eventtypefilter between.*).</summary>
        internal static void End()
        {
            // Unwinding any unbalanced nested clips back to the root clip restores s_Enabled = true
            // (matching root-clip visibility); normal root End() preserves s_Enabled = true.
            if (s_Stack.Count > 1) s_Enabled = true;
            s_Stack.Clear();
            s_Matrix = Matrix4x4.identity;
            s_Inverse = Matrix4x4.identity;
        }

        /// <summary>The clips as before any GUI pass (for unit tests).</summary>
        internal static void ClearForTests()
        {
            End();
            s_Enabled = false;
        }

        /// <summary>Starts the GUI of a UI Toolkit IMGUIContainer: its coordinates start at
        /// <paramref name="origin"/> and <paramref name="clip"/> (absolute) is all it shows. Not a
        /// group: an event already in the container's coordinates stays as it is.</summary>
        internal static void BeginContainer(Vector2 origin, Rect clip)
        {
            s_Stack.Clear();
            s_Stack.Add(new Entry { Rect = clip, Visible = clip, Offset = origin });
            s_DrawBounds = clip;
            s_IsContainer = true;
            s_Matrix = Matrix4x4.identity;
            s_Inverse = Matrix4x4.identity;
            s_WindowMouse = Event.current != null ? Event.current.mousePosition + origin : default;
            RecomputeEnabled();
        }

        /// <summary>The clips and matrix of a GUI pass that another one interrupts.</summary>
        internal struct State
        {
            internal object Stack;
            internal Matrix4x4 Matrix, Inverse;
            internal Vector2 WindowMouse;
            internal Rect DrawBounds;
            internal bool IsContainer;
            internal bool Enabled;
        }

        internal static State Save() => new State
        {
            Stack = s_Stack.ToArray(),
            Matrix = s_Matrix,
            Inverse = s_Inverse,
            WindowMouse = s_WindowMouse,
            DrawBounds = s_DrawBounds,
            IsContainer = s_IsContainer,
            Enabled = s_Enabled,
        };

        internal static void Restore(State state)
        {
            s_Stack.Clear();
            s_Stack.AddRange((Entry[])state.Stack);
            s_Matrix = state.Matrix;
            s_Inverse = state.Inverse;
            s_WindowMouse = state.WindowMouse;
            s_DrawBounds = state.DrawBounds;
            s_IsContainer = state.IsContainer;
            s_Enabled = state.Enabled;
        }

        internal static int Depth => s_Stack.Count;

        internal static bool enabled => Compat.GuiMouseButtonClipMeasured ? s_Enabled : s_Stack.Count > 0;

        static Entry Top => s_Stack.Count > 0 ? s_Stack[s_Stack.Count - 1] : new Entry { Rect = ScreenRect, Visible = ScreenRect };

        static Rect ScreenRect => new Rect(0, 0, Screen.width, Screen.height);

        /// <summary>Clips to <paramref name="screenRect"/> (in the current coordinates); inside it the
        /// origin is its corner moved by <paramref name="scrollOffset"/>.</summary>
        internal static void Push(Rect screenRect, Vector2 scrollOffset, Vector2 renderOffset, bool resetOffset)
        {
            if (EditorGuiStream.IsRecording)
            {
                var absClip = resetOffset ? screenRect : new Rect(screenRect.position + Top.Offset, screenRect.size);
                EditorGuiStream.RecordBeginClip(absClip);
            }
            var parent = Top;
            var abs = resetOffset ? screenRect : new Rect(screenRect.position + parent.Offset, screenRect.size);
            var visible = Intersect(parent.Visible, abs);
            var entry = new Entry { Rect = abs, Visible = visible, Offset = abs.position + scrollOffset + renderOffset };
            s_Stack.Add(entry);
            RecomputeEnabled();
            ApplyMouse();
        }

        internal static void Pop()
        {
            if (s_Stack.Count <= 1)
            {
                Debug.LogError("GUI Error: You are popping more GUIClips than you pushed. Make sure they are balanced.");
                return;
            }
            s_Stack.RemoveAt(s_Stack.Count - 1);
            RecomputeEnabled();
            ApplyMouse();
            if (EditorGuiStream.IsRecording)
                EditorGuiStream.RecordEndClip();
        }

        /// <summary>Gives the current event the pass's mouse position in the current clip and matrix.</summary>
        static void ApplyMouse()
        {
            var e = Event.current;
            if (e != null) e.mousePosition = Clip(s_WindowMouse);
        }

        static Rect Intersect(Rect a, Rect b)
        {
            float x0 = Math.Max(a.xMin, b.xMin), y0 = Math.Max(a.yMin, b.yMin);
            float x1 = Math.Min(a.xMax, b.xMax), y1 = Math.Min(a.yMax, b.yMax);
            return new Rect(x0, y0, Math.Max(0f, x1 - x0), Math.Max(0f, y1 - y0));
        }

        /// <summary>The visible part of the innermost group, in its coordinates; all zero when
        /// nothing of it is visible (measured: tests/projects/imguitreeview clip/*).</summary>
        internal static Rect visibleRect
        {
            get
            {
                var top = Top;
                if (top.Visible.width <= 0f || top.Visible.height <= 0f) return Rect.zero;
                if (s_Stack.Count == 1 && !s_IsContainer && !s_Matrix.isIdentity && top.Visible == k_RootClip)
                    return TransformBounds(s_Inverse, top.Visible);
                return new Rect(top.Visible.position - top.Offset, top.Visible.size);
            }
        }

        /// <summary>The visible part of the innermost group, absolute (measured:
        /// tests/projects/imguitreeview clip/*).</summary>
        internal static Rect topmostRect => Top.Visible;

        /// <summary>The innermost group's rect in absolute coordinates.</summary>
        internal static Rect GetTopRect() => Top.Rect;

        /// <summary>The part of the innermost group that draws on screen: at the root pass the
        /// viewport bounds directly (matching the root clip's post-matrix physical bounds); for a
        /// nested group, its visible rect transformed through <see cref="GUI.matrix"/> and clamped
        /// to the viewport so <see cref="GUI.matrix"/> is not applied to the viewport.</summary>
        internal static Rect ScreenDrawn
        {
            get
            {
                if (s_Stack.Count == 1)
                    return s_IsContainer ? s_DrawBounds : Intersect(Top.Visible, s_DrawBounds);
                var visible = Top.Visible;
                if (visible.width <= 0f || visible.height <= 0f) return Rect.zero;
                return Intersect(ToScreen(visible), s_DrawBounds);
            }
        }

        internal static Vector2 Offset => Top.Offset;

        public static Vector2 Unclip(Vector2 pos) => (Vector2)s_Matrix.MultiplyPoint(pos) + Top.Offset;

        public static Rect Unclip(Rect rect)
        {
            var min = Unclip(rect.min);
            var max = Unclip(rect.max);
            return new Rect(min.x, min.y, max.x - min.x, max.y - min.y);
        }

        public static Vector2 Clip(Vector2 absolutePos) => (Vector2)s_Inverse.MultiplyPoint(absolutePos) - Top.Offset;

        public static Rect Clip(Rect absoluteRect)
        {
            var min = Clip(absoluteRect.min);
            var max = Clip(absoluteRect.max);
            return new Rect(min.x, min.y, max.x - min.x, max.y - min.y);
        }

        internal static Matrix4x4 GetMatrix() => s_Matrix;

        /// <summary>Sets GUI.matrix; the mouse position is carried into the new space.</summary>
        internal static void SetMatrix(Matrix4x4 m)
        {
            if (Mathf.Approximately(m.determinant, 0f))
            {
                Debug.LogError("Ignoring invalid matrix assigned to GUI.matrix - the matrix needs to be invertible. Did you scale by 0 on Z-axis?");
                return;
            }
            s_Matrix = m;
            s_Inverse = m.inverse;
            if (s_Stack.Count > 0) RecomputeEnabled();
            ApplyMouse();
        }

        internal static Vector2 GUIToScreen(Vector2 local) => s_Matrix.MultiplyPoint(local + Top.Offset);

        internal static Vector2 ScreenToGUI(Vector2 screen) => (Vector2)s_Inverse.MultiplyPoint(screen) - Top.Offset;

        /// <summary>How far past a device pixel a coordinate still rounds down to it.</summary>
        const float PixelSnapOffset = 0.48f;

        /// <summary>A GUI point on the device's pixel grid, as a style's content is placed: its
        /// screen position rounds to whole pixels at <see cref="PixelSnapOffset"/>, x from the
        /// screen's left and y from its bottom (so a half pixel moves right and down). Matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/imguiskin text-paint.png.</summary>
        internal static Vector2 SnapToPixels(Vector2 local)
        {
            float scale = GUIUtility.pixelsPerPoint;
            float height = Screen.height;
            if (!(scale > 0f) || !(height > 0f)) return local;
            var screen = GUIToScreen(local) * scale;
            return ScreenToGUI(new Vector2(SnapFromLeft(screen.x), SnapFromBottom(screen.y, height)) / scale);
        }

        /// <summary>A screen x in pixels on the pixel grid.</summary>
        internal static float SnapFromLeft(float x) => Mathf.Floor(x + PixelSnapOffset);

        /// <summary>A screen y in pixels (down from the top of a screen <paramref name="height"/>
        /// pixels high) on the pixel grid, rounded as measured from the bottom.</summary>
        internal static float SnapFromBottom(float y, float height) => height - Mathf.Floor(height - y + PixelSnapOffset);

        /// <summary>A rect on the device's pixel grid: its top left snapped, then its bottom right
        /// that far from the snapped corner, snapped as well.</summary>
        internal static Rect SnapToPixels(Rect local)
        {
            var min = SnapToPixels(local.position);
            var max = SnapToPixels(min + local.size);
            return new Rect(min, max - min);
        }

        /// <summary>An absolute rect through the matrix: its bounds on the screen.</summary>
        internal static Rect ToScreen(Rect absolute) => TransformBounds(s_Matrix, absolute);

        static Rect TransformBounds(Matrix4x4 matrix, Rect rect)
        {
            if (matrix.isIdentity) return rect;
            var a = (Vector2)matrix.MultiplyPoint(new Vector2(rect.xMin, rect.yMin));
            var b = (Vector2)matrix.MultiplyPoint(new Vector2(rect.xMax, rect.yMin));
            var c = (Vector2)matrix.MultiplyPoint(new Vector2(rect.xMax, rect.yMax));
            var d = (Vector2)matrix.MultiplyPoint(new Vector2(rect.xMin, rect.yMax));
            return Rect.MinMaxRect(
                Math.Min(Math.Min(a.x, b.x), Math.Min(c.x, d.x)), Math.Min(Math.Min(a.y, b.y), Math.Min(c.y, d.y)),
                Math.Max(Math.Max(a.x, b.x), Math.Max(c.x, d.x)), Math.Max(Math.Max(a.y, b.y), Math.Max(c.y, d.y)));
        }
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;
    using UnityEngine.TextCore;
    using UnityEngine.TextCore.Text;

    /// <summary>
    /// What UnityGUI draws in a frame: textured, tinted quads in screen pixels, each with the clip
    /// rect in force, batched by texture, clip and shader. They become one mesh drawn over
    /// everything else (after the screen-space overlay canvases) with Unity's IMGUI shaders.
    /// </summary>
    internal static class GuiRender
    {
        /// <summary>The IMGUI shader a batch is drawn with (<see cref="GuiMaterial"/>).</summary>
        internal enum Kind
        {
            /// <summary>Hidden/Internal-GUITextureClip: a texture tinted by the vertex colours.</summary>
            Texture,
            /// <summary>Hidden/Internal-GUITextureClipText: glyphs, the font's alpha.</summary>
            Text,
            /// <summary>Hidden/Internal-GUITextureBlit: the texture's colour without its alpha, the
            /// tint's alpha blending it (GUI.DrawTexture and DrawTextureWithTexCoords with
            /// alphaBlend false).</summary>
            Blit,
            /// <summary>Hidden/Internal-GUIRoundedRect: one GUI.DrawTexture with border widths or
            /// corner radiuses, its parameters per draw.</summary>
            Rounded,
            /// <summary>Text from a signed distance field atlas, drawn with its font asset's own
            /// material (Hidden/TextCore/Distance Field SSD).</summary>
            DistanceFieldText,
            /// <summary>A texture preview of EditorGUI (DrawPreviewTexture and its kin): its material,
            /// with the material's values as they were at the call.</summary>
            Material,
        }

        struct Batch
        {
            internal Texture Texture;
            internal Rect Clip;
            internal Kind Kind;
            /// <summary>The material of a <see cref="Kind.DistanceFieldText"/> batch: its font asset's.</summary>
            internal Material Material;
            internal List<int> Indices;
            /// <summary>A rounded draw: its vertices are in GUI coordinates (the shader measures its
            /// rect there), placed on the screen by <see cref="ToScreen"/> (GUI.matrix and the clip
            /// offset); its shader parameters.</summary>
            internal Matrix4x4 ToScreen;
            internal int FirstVertex, VertexCount;
            internal Dictionary<int, object> Properties;
            /// <summary>Drawn without the clip rect (a caller's material that does not clip itself).</summary>
            internal bool Unclipped;
        }

        static readonly List<Vector3> s_Positions = new List<Vector3>();
        static readonly List<Color32> s_Colors = new List<Color32>();
        static readonly List<Vector2> s_Uvs = new List<Vector2>();
        /// <summary>The second texture coordinates, which only text reads: a negative y marks a
        /// bold glyph of a distance field font.</summary>
        static readonly List<Vector2> s_Uvs2 = new List<Vector2>();
        static readonly Vector2 s_RegularGlyph = new Vector2(0f, 1f);
        static readonly List<Batch> s_Batches = new List<Batch>();
        static readonly Stack<List<int>> s_Spare = new Stack<List<int>>();
        static readonly List<Rect> s_ExtraClips = new List<Rect>();
        /// <summary>Per-draw parameters of rounded draws, reused from frame to frame.</summary>
        static readonly List<Dictionary<int, object>> s_RoundedProperties = new List<Dictionary<int, object>>();
        static int s_RoundedUsed;
        /// <summary>The material values of preview draws, reused from frame to frame with the
        /// material they were taken from (a value that did not change keeps its box; another
        /// material starts the slot afresh).</summary>
        static readonly List<Dictionary<int, object>> s_MaterialProperties = new List<Dictionary<int, object>>();
        static readonly List<Material> s_MaterialOwners = new List<Material>();
        static int s_MaterialUsed;
        /// <summary>Temporary render textures a preview draw reads, released once the frame's draws
        /// are collected.</summary>
        static readonly List<RenderTexture> s_ReleaseAfterCollect = new List<RenderTexture>();

        /// <summary>Whether the frame's GUI pass (<see cref="GuiDispatch"/>) is running.</summary>
        internal static bool Painting;

        /// <summary>GL's matrices as the GUI pass loaded them for the current script, and the render
        /// target the frame's pass began with.</summary>
        internal static Matrix4x4 PassProjection, PassModelView;
        internal static RenderTexture PassTarget;
        /// <summary>The GfxStream color handle active when the GUI pass began (0 for screen, or the
        /// active SRP camera target).</summary>
        internal static ulong PassGfxTarget;
        /// <summary>True once a mid-pass flush has emitted GUI draws into GfxStream in the current Repaint attempt.</summary>
        internal static bool FlushedDuringAttempt;

        /// <summary>Whether a draw now goes where the GUI pass draws: the frame's GUI pass, with the
        /// target and GL's matrices the pass's own (a script that set another render texture or
        /// other matrices draws there instead).</summary>
        internal static bool DrawsIntoGuiPass =>
            Painting && UnityEngine.Rendering.GraphicsTexture.ActiveStandalone == null && ReferenceEquals(RenderTexture.ActiveTarget, PassTarget)
            && Immediate.Projection.Equals(PassProjection) && Immediate.ModelView.Equals(PassModelView);

        /// <summary>A mesh per flush in a frame: an earlier flush in the same frame may still be
        /// queued when a later immediate draw interleaves with GUI draws.</summary>
        static readonly List<Mesh> s_Meshes = new List<Mesh>();
        static int s_MeshesUsed, s_MeshFrame = -1;
        static readonly List<FrameBuilder.DrawItem> s_FlushItems = new List<FrameBuilder.DrawItem>();

        internal static bool HasBatches => s_Batches.Count > 0;
        internal static int QuadCount => s_Positions.Count / 4;

        static void ClearBatches()
        {
            s_Positions.Clear();
            s_Colors.Clear();
            s_Uvs.Clear();
            s_Uvs2.Clear();
            foreach (var b in s_Batches)
            {
                b.Indices.Clear();
                s_Spare.Push(b.Indices);
            }
            s_Batches.Clear();
            s_RoundedUsed = 0;
            s_MaterialUsed = 0;
        }

        internal static void Clear()
        {
            ClearBatches();
            FlushedDuringAttempt = false;
            s_ExtraClips.Clear();
        }

        /// <summary>Clips further drawing to a rect (in the current coordinates) as well.</summary>
        internal static void PushClip(Rect local)
        {
            var abs = new Rect(local.position + GUIClip.Offset, local.size);
            s_ExtraClips.Add(GUIClip.ToScreen(abs));
        }

        internal static void ClearClips() => s_ExtraClips.Clear();

        internal static void PopClip()
        {
            if (s_ExtraClips.Count > 0) s_ExtraClips.RemoveAt(s_ExtraClips.Count - 1);
        }

        /// <summary>The clip rect on the screen (top-left pixels).</summary>
        static Rect CurrentClip()
        {
            var clip = GUIClip.ScreenDrawn;
            foreach (var extra in s_ExtraClips)
            {
                float x0 = Math.Max(clip.xMin, extra.xMin), y0 = Math.Max(clip.yMin, extra.yMin);
                float x1 = Math.Min(clip.xMax, extra.xMax), y1 = Math.Min(clip.yMax, extra.yMax);
                clip = new Rect(x0, y0, Math.Max(0f, x1 - x0), Math.Max(0f, y1 - y0));
            }
            return clip;
        }

        /// <summary>The batch the next triangles go to: the last one when it has the same texture,
        /// clip and shader, else a new one after it (draw order is call order).</summary>
        static List<int> BatchFor(Texture texture, Kind kind, Rect clip, Material material = null)
        {
            if (s_Batches.Count > 0)
            {
                var last = s_Batches[s_Batches.Count - 1];
                if (last.Texture == texture && last.Clip == clip && last.Kind == kind && ReferenceEquals(last.Material, material)) return last.Indices;
            }
            var indices = s_Spare.Count > 0 ? s_Spare.Pop() : new List<int>();
            s_Batches.Add(new Batch { Texture = texture, Clip = clip, Kind = kind, Material = material, Indices = indices });
            return indices;
        }

        /// <summary>A quad from local corners (top left, top right, bottom right, bottom left) and
        /// the matching texture coordinates.</summary>
        static void Quad(Texture texture, Vector2 tl, Vector2 tr, Vector2 br, Vector2 bl,
            Vector2 uvTl, Vector2 uvTr, Vector2 uvBr, Vector2 uvBl, Color32 color, Kind kind = Kind.Texture) =>
            Quad(texture, tl, tr, br, bl, uvTl, uvTr, uvBr, uvBl, color, color, color, color, s_RegularGlyph, kind, null);

        static void Quad(Texture texture, Vector2 tl, Vector2 tr, Vector2 br, Vector2 bl,
            Vector2 uvTl, Vector2 uvTr, Vector2 uvBr, Vector2 uvBl, Color32 colorTl, Color32 colorTr, Color32 colorBr, Color32 colorBl,
            Vector2 uv2, Kind kind, Material material)
        {
            var clip = CurrentClip();
            if (clip.width <= 0f || clip.height <= 0f) return;
            var indices = BatchFor(texture, kind, clip, material);
            int start = s_Positions.Count;
            s_Positions.Add(GUIClip.GUIToScreen(tl));
            s_Positions.Add(GUIClip.GUIToScreen(tr));
            s_Positions.Add(GUIClip.GUIToScreen(br));
            s_Positions.Add(GUIClip.GUIToScreen(bl));
            s_Uvs.Add(uvTl);
            s_Uvs.Add(uvTr);
            s_Uvs.Add(uvBr);
            s_Uvs.Add(uvBl);
            s_Colors.Add(colorTl);
            s_Colors.Add(colorTr);
            s_Colors.Add(colorBr);
            s_Colors.Add(colorBl);
            for (int i = 0; i < 4; i++) s_Uvs2.Add(uv2);
            indices.Add(start);
            indices.Add(start + 1);
            indices.Add(start + 2);
            indices.Add(start + 2);
            indices.Add(start + 3);
            indices.Add(start);
        }

        /// <summary>A texture stretched over a rect; <paramref name="uv"/> is in texture space (v up).</summary>
        internal static void DrawTexture(Rect rect, Texture texture, Rect uv, Color color) => DrawTexture(rect, texture, uv, color, true);

        /// <summary>A texture stretched over a rect: blended by its alpha, or (<paramref name="alphaBlend"/>
        /// false) by the tint's alone (<see cref="Kind.Blit"/>): GUI.DrawTexture's and
        /// GUI.DrawTextureWithTexCoords' quad.</summary>
        internal static void DrawTexture(Rect rect, Texture texture, Rect uv, Color color, bool alphaBlend)
        {
            if (texture == null || rect.width == 0f || rect.height == 0f) return;
            Quad(texture,
                new Vector2(rect.xMin, rect.yMin), new Vector2(rect.xMax, rect.yMin), new Vector2(rect.xMax, rect.yMax), new Vector2(rect.xMin, rect.yMax),
                new Vector2(uv.xMin, uv.yMax), new Vector2(uv.xMax, uv.yMax), new Vector2(uv.xMax, uv.yMin), new Vector2(uv.xMin, uv.yMin),
                color, alphaBlend ? Kind.Texture : Kind.Blit);
        }

        static readonly int s_RectId = Shader.PropertyToID("_Rect");
        static readonly int s_CornerRadiusesId = Shader.PropertyToID("_CornerRadiuses");
        static readonly int s_BorderWidthsId = Shader.PropertyToID("_BorderWidths");
        static readonly int s_SmoothCornersId = Shader.PropertyToID("_SmoothCorners");

        /// <summary>GUI.DrawTexture with border widths (left, top, right, bottom) or corner
        /// radiuses (top-left, top-right, bottom-right, bottom-left): one quad over
        /// <paramref name="rect"/> (local GUI coordinates) drawn with Unity's rounded-rect IMGUI
        /// shader, which shapes, anti-aliases and patterns it in the pixel shader.</summary>
        internal static void DrawRoundedTexture(Rect rect, Texture texture, Rect uv, Color color, Vector4 borderWidths, Vector4 cornerRadiuses)
        {
            if (texture == null || !(rect.width > 0f) || !(rect.height > 0f)) return;
            var clip = CurrentClip();
            if (clip.width <= 0f || clip.height <= 0f) return;
            if (s_RoundedUsed == s_RoundedProperties.Count)
                s_RoundedProperties.Add(new Dictionary<int, object>
                {
                    [s_RectId] = new float[4], [s_CornerRadiusesId] = new float[4], [s_BorderWidthsId] = new float[4], [s_SmoothCornersId] = 1f,
                });
            var properties = s_RoundedProperties[s_RoundedUsed++];
            Set((float[])properties[s_RectId], rect.x, rect.y, rect.width, rect.height);
            Set((float[])properties[s_CornerRadiusesId], cornerRadiuses.x, cornerRadiuses.y, cornerRadiuses.z, cornerRadiuses.w);
            Set((float[])properties[s_BorderWidthsId], borderWidths.x, borderWidths.y, borderWidths.z, borderWidths.w);
            int start = s_Positions.Count;
            s_Positions.Add(new Vector2(rect.xMin, rect.yMin));
            s_Positions.Add(new Vector2(rect.xMax, rect.yMin));
            s_Positions.Add(new Vector2(rect.xMax, rect.yMax));
            s_Positions.Add(new Vector2(rect.xMin, rect.yMax));
            s_Uvs.Add(new Vector2(uv.xMin, uv.yMax));
            s_Uvs.Add(new Vector2(uv.xMax, uv.yMax));
            s_Uvs.Add(new Vector2(uv.xMax, uv.yMin));
            s_Uvs.Add(new Vector2(uv.xMin, uv.yMin));
            Color32 tint = color;
            for (int i = 0; i < 4; i++) s_Colors.Add(tint);
            for (int i = 0; i < 4; i++) s_Uvs2.Add(s_RegularGlyph);
            var indices = s_Spare.Count > 0 ? s_Spare.Pop() : new List<int>();
            indices.Add(start);
            indices.Add(start + 1);
            indices.Add(start + 2);
            indices.Add(start + 2);
            indices.Add(start + 3);
            indices.Add(start);
            s_Batches.Add(new Batch
            {
                Texture = texture, Clip = clip, Kind = Kind.Rounded, Indices = indices,
                ToScreen = GUIClip.GetMatrix() * Matrix4x4.Translate(GUIClip.Offset),
                FirstVertex = start, VertexCount = 4, Properties = properties,
            });
        }

        /// <summary>A texture preview drawn in the GUI pass, where the GUI's own draws are, in call
        /// order (Unity's preview draws at once there with Graphics.DrawTexture), with the material's
        /// floats, integers and vectors as they are now (a later set does not change it).
        /// <paramref name="rect"/> is in GUI coordinates; the colour is the vertex colour as given
        /// (Graphics.DrawTexture's). <paramref name="clip"/>: the GUI clip applies (a preview shader
        /// clips by the GUI clip texture; a caller's material is drawn unclipped: unmeasured).</summary>
        internal static void DrawMaterialTexture(Rect rect, Texture texture, Rect uv, Color color, Material material, bool clip)
        {
            var clipRect = CurrentClip();
            if (clip && (clipRect.width <= 0f || clipRect.height <= 0f)) return;
            if (s_MaterialUsed == s_MaterialProperties.Count)
            {
                s_MaterialProperties.Add(new Dictionary<int, object>());
                s_MaterialOwners.Add(null);
            }
            var properties = s_MaterialProperties[s_MaterialUsed];
            if (!ReferenceEquals(s_MaterialOwners[s_MaterialUsed], material))
            {
                properties.Clear();
                s_MaterialOwners[s_MaterialUsed] = material;
            }
            s_MaterialUsed++;
            Snapshot(material, properties);
            Color32 tint = color;
            var indices = s_Spare.Count > 0 ? s_Spare.Pop() : new List<int>();
            s_Batches.Add(new Batch { Texture = texture, Clip = clipRect, Kind = Kind.Material, Material = material, Indices = indices, Properties = properties, Unclipped = !clip });
            int start = s_Positions.Count;
            s_Positions.Add(GUIClip.GUIToScreen(new Vector2(rect.xMin, rect.yMin)));
            s_Positions.Add(GUIClip.GUIToScreen(new Vector2(rect.xMax, rect.yMin)));
            s_Positions.Add(GUIClip.GUIToScreen(new Vector2(rect.xMax, rect.yMax)));
            s_Positions.Add(GUIClip.GUIToScreen(new Vector2(rect.xMin, rect.yMax)));
            s_Uvs.Add(new Vector2(uv.xMin, uv.yMax));
            s_Uvs.Add(new Vector2(uv.xMax, uv.yMax));
            s_Uvs.Add(new Vector2(uv.xMax, uv.yMin));
            s_Uvs.Add(new Vector2(uv.xMin, uv.yMin));
            for (int i = 0; i < 4; i++) s_Colors.Add(tint);
            for (int i = 0; i < 4; i++) s_Uvs2.Add(s_RegularGlyph);
            indices.Add(start);
            indices.Add(start + 1);
            indices.Add(start + 2);
            indices.Add(start + 2);
            indices.Add(start + 3);
            indices.Add(start);
        }

        /// <summary>A temporary render texture a preview draw of this frame reads: released once the
        /// frame's draws are collected.</summary>
        internal static void ReleaseAfterCollect(RenderTexture temporary) => s_ReleaseAfterCollect.Add(temporary);

        /// <summary>The material's floats, integers and vectors into <paramref name="into"/>, keeping
        /// the boxes of values that did not change (its textures, matrices and arrays stay the
        /// material's own: unmeasured if changed between two draws of one frame).</summary>
        static void Snapshot(Material material, Dictionary<int, object> into)
        {
            foreach (var pair in material.m_Floats)
                if (!(into.TryGetValue(pair.Key, out var old) && old is float f && f == pair.Value)) into[pair.Key] = pair.Value;
            foreach (var pair in material.m_Ints)
                if (!(into.TryGetValue(pair.Key, out var old) && old is int i && i == pair.Value)) into[pair.Key] = pair.Value;
            foreach (var pair in material.m_Vectors)
                if (!(into.TryGetValue(pair.Key, out var old) && old is Vector4 v && v == pair.Value)) into[pair.Key] = pair.Value;
        }

        static void Set(float[] into, float a, float b, float c, float d)
        {
            into[0] = a;
            into[1] = b;
            into[2] = c;
            into[3] = d;
        }

        internal static void FillRect(Rect rect, Color color) => DrawTexture(rect, Texture2D.whiteTexture, new Rect(0, 0, 1, 1), color);

        /// <summary>A texture nine-sliced by its border (pixels): corners keep their size, edges and
        /// the middle stretch.</summary>
        internal static void DrawSliced(Rect rect, Texture texture, RectOffset border, Color color)
        {
            if (texture == null || rect.width <= 0f || rect.height <= 0f) return;
            if (border == null || (border.left == 0 && border.right == 0 && border.top == 0 && border.bottom == 0))
            {
                DrawTexture(rect, texture, new Rect(0, 0, 1, 1), color);
                return;
            }
            float tw = Math.Max(1, texture.width), th = Math.Max(1, texture.height);
            // Borders shrink together when the rect is smaller than they are.
            float l = border.left, r = border.right, t = border.top, b = border.bottom;
            float sx = l + r > rect.width ? rect.width / (l + r) : 1f;
            float sy = t + b > rect.height ? rect.height / (t + b) : 1f;
            float[] xs = { rect.xMin, rect.xMin + l * sx, rect.xMax - r * sx, rect.xMax };
            float[] ys = { rect.yMin, rect.yMin + t * sy, rect.yMax - b * sy, rect.yMax };
            float[] us = { 0f, l / tw, 1f - r / tw, 1f };
            // Texture rows go up: the top of the rect is v = 1.
            float[] vs = { 1f, 1f - t / th, b / th, 0f };
            for (int j = 0; j < 3; j++)
            {
                if (ys[j + 1] <= ys[j]) continue;
                for (int i = 0; i < 3; i++)
                {
                    if (xs[i + 1] <= xs[i]) continue;
                    Quad(texture,
                        new Vector2(xs[i], ys[j]), new Vector2(xs[i + 1], ys[j]), new Vector2(xs[i + 1], ys[j + 1]), new Vector2(xs[i], ys[j + 1]),
                        new Vector2(us[i], vs[j]), new Vector2(us[i + 1], vs[j]), new Vector2(us[i + 1], vs[j + 1]), new Vector2(us[i], vs[j + 1]),
                        color);
                }
            }
        }

        /// <summary>The glyph quads of a generated text, whose vertices are in the rect the text
        /// was generated for (y down from its top); <paramref name="origin"/> is that rect's top
        /// left in GUI coordinates. Each font material is its own batch: a distance field atlas
        /// draws with the font asset's material, a bitmap one as glyph alpha, a colour one (emoji)
        /// as a texture.</summary>
        internal static void DrawText(Vector2 origin, TextInfo textInfo)
        {
            var meshes = textInfo?.meshInfo;
            if (meshes == null) return;
            for (int m = 0; m < meshes.Length; m++)
            {
                var vertices = meshes[m].vertexData;
                int count = meshes[m].vertexCount & ~3;
                if (count == 0 || vertices == null) continue;
                var material = meshes[m].material;
                var atlas = material != null ? material.mainTexture as Texture2D : null;
                if (atlas == null) continue;
                Kind kind;
                if (!TextGeneratorUtilities.IsBitmapRendering(meshes[m].glyphRenderMode) && atlas.format == TextureFormat.Alpha8)
                {
                    kind = Kind.DistanceFieldText;
                    PrepareTextMaterial(material);
                }
                else
                {
                    kind = atlas.format == TextureFormat.Alpha8 ? Kind.Text : Kind.Texture;
                    material = null;
                }
                // A quad's vertices: bottom left, top left, top right, bottom right.
                for (int i = 0; i < count; i += 4)
                {
                    ref var bl = ref vertices[i];
                    ref var tl = ref vertices[i + 1];
                    ref var tr = ref vertices[i + 2];
                    ref var br = ref vertices[i + 3];
                    Quad(atlas,
                        origin + (Vector2)tl.position, origin + (Vector2)tr.position, origin + (Vector2)br.position, origin + (Vector2)bl.position,
                        tl.uv0, tr.uv0, br.uv0, bl.uv0, tl.color, tr.color, br.color, bl.color, bl.uv2, kind, material);
                }
            }
        }

        static readonly HashSet<int> s_PreparedTextMaterials = new HashSet<int>();

        /// <summary>A font asset's material draws in IMGUI without a clip texture (Unbound clips by
        /// the draws' clip rects, as for the IMGUI shaders of <see cref="GuiMaterial"/>).</summary>
        static void PrepareTextMaterial(Material material)
        {
            if (!s_PreparedTextMaterials.Add(material.GetInstanceID())) return;
            material.SetTexture("_GUIClipTexture", Texture2D.whiteTexture);
            material.SetMatrix("unity_GUIClipTextureMatrix", Matrix4x4.zero);
        }

        /// <summary>Emits any pending GUI batches to the GUI pass target right now and clears the
        /// batch buffers, keeping clip stacks and temporary release tracking intact for the rest of
        /// the pass.</summary>
        internal static void FlushPending()
        {
            if (s_Batches.Count == 0) return;
            s_FlushItems.Clear();
            try
            {
                CollectBatches(s_FlushItems);
                if (s_FlushItems.Count == 0) return;
                var saved = GfxStream.Current;
                if (saved.Color != PassGfxTarget) GfxStream.SetTarget(PassGfxTarget);
                GfxStream.Viewport(new Rect(0, 0, Screen.width, Screen.height));
                GfxStream.Camera(Matrix4x4.identity, Matrix4x4.Ortho(0, Screen.width, 0, Screen.height, -100000f, 100000f), GfxStream.CameraOverlay);
                FrameBuilder.EmitGuiItems(s_FlushItems);
                FlushedDuringAttempt = true;
                GfxStream.Restore(saved);
            }
            finally
            {
                s_FlushItems.Clear();
                ClearBatches();
            }
        }

        internal static void ReleaseTemporaries()
        {
            foreach (var temporary in s_ReleaseAfterCollect) RenderTexture.ReleaseTemporary(temporary);
            s_ReleaseAfterCollect.Clear();
        }

        static Mesh NextMesh()
        {
            if (s_MeshFrame != Time.frameCount) { s_MeshFrame = Time.frameCount; s_MeshesUsed = 0; }
            if (s_MeshesUsed == s_Meshes.Count) s_Meshes.Add(null);
            var mesh = s_Meshes[s_MeshesUsed];
            if (mesh == null)
            {
                using (ObjectRegistry.AsAssets())
                    mesh = new Mesh { name = "IMGUI" };
                mesh.hideFlags = HideFlags.HideAndDontSave;
                mesh.IsPersistentAsset = true;
                s_Meshes[s_MeshesUsed] = mesh;
            }
            s_MeshesUsed++;
            return mesh;
        }

        static void CollectBatches(List<FrameBuilder.DrawItem> into)
        {
            if (s_Batches.Count == 0) return;
            var guiMesh = NextMesh();
            float height = Screen.height;
            var positions = new Vector3[s_Positions.Count];
            for (int i = 0; i < positions.Length; i++)
            {
                var p = s_Positions[i];
                positions[i] = new Vector3(p.x, height - p.y, 0f);
            }
            // Rounded draws keep their GUI coordinates; their draw's matrix places them.
            foreach (var b in s_Batches)
                for (int i = b.FirstVertex; i < b.FirstVertex + b.VertexCount; i++)
                    positions[i] = s_Positions[i];
            guiMesh.Clear();
            guiMesh.vertices = positions;
            guiMesh.colors32 = s_Colors.ToArray();
            guiMesh.uv = s_Uvs.ToArray();
            guiMesh.uv2 = s_Uvs2.ToArray();
            guiMesh.subMeshCount = s_Batches.Count;
            for (int i = 0; i < s_Batches.Count; i++)
                guiMesh.SetTriangles(s_Batches[i].Indices, i, true);
            guiMesh.UpdateBounds();
            ulong mesh = guiMesh.Sync();
            CollectItems(mesh, height, into, guiMesh);
        }

        static readonly Material[] s_Materials = new Material[4];
        static readonly string[] s_ShaderNames =
            { "Hidden/Internal-GUITextureClip", "Hidden/Internal-GUITextureClipText", "Hidden/Internal-GUITextureBlit", "Hidden/Internal-GUIRoundedRect" };
        static readonly int s_ManualTex2SRGB = Shader.PropertyToID("_ManualTex2SRGB");
        /// <summary>The _ManualTex2SRGB each material was given last (-1: none yet).</summary>
        static readonly float[] s_ToGamma = { -1f, -1f, -1f, -1f };

        /// <summary>Unity's own IMGUI shaders, one per <see cref="Kind"/>. Unbound clips by the
        /// draws' clip rects, so their clip texture passes everything. In a linear project the
        /// texture's colours are turned to gamma (_ManualTex2SRGB) and the draws store their output
        /// unconverted (<see cref="FrameBuilder.DrawItem.GammaImgui"/>): IMGUI blends and tints in
        /// gamma space (matches the Unity 6000.0.71f1 Editor, tests/projects/urpoverlayui imgui and
        /// imgui_builtin; tests/projects/uialphaborders imgui).</summary>
        static Material GuiMaterial(Kind kind)
        {
            int k = (int)kind;
            ref var material = ref s_Materials[k];
            if (material == null)
            {
                using (ObjectRegistry.AsAssets())
                    material = new Material(Shader.Find(s_ShaderNames[k])) { name = "IMGUI " + kind };
                material.IsPersistentAsset = true;
                material.hideFlags = HideFlags.HideAndDontSave;
                material.SetTexture("_GUIClipTexture", Texture2D.whiteTexture);
                material.SetMatrix("unity_GUIClipTextureMatrix", Matrix4x4.zero);
                material.SetColor("_Color", Color.white);
                s_ToGamma[k] = -1f;
            }
            // Set only when it changes (a set sends the material to the renderer again; the
            // shaders declare no such property, so it is not read back).
            float toGamma = QualitySettings.activeColorSpace == ColorSpace.Linear ? 1f : 0f;
            if (s_ToGamma[k] != toGamma)
            {
                material.SetFloat(s_ManualTex2SRGB, toGamma);
                s_ToGamma[k] = toGamma;
            }
            return material;
        }

        /// <summary>One draw per batch, in batch (call) order, of submesh i of the frame's mesh, with
        /// the IMGUI shader of its kind (<see cref="GuiMaterial"/>); a rounded draw with its own
        /// parameters and its GUI-to-screen matrix (the mesh's screen runs from the bottom left).</summary>
        internal static void CollectItems(ulong mesh, float height, List<FrameBuilder.DrawItem> into, Mesh guiMesh = null)
        {
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            var flip = Matrix4x4.identity;
            flip.m11 = -1f;
            flip.m13 = height;
            for (int i = 0; i < s_Batches.Count; i++)
            {
                var b = s_Batches[i];
                // A material of its own that was destroyed after the draw: nothing to draw with.
                if (b.Kind is Kind.Material or Kind.DistanceFieldText && b.Material == null) continue;
                var material = b.Material != null ? b.Material : GuiMaterial(b.Kind);
                Unbound.Runtime.Profiling.RenderStats.MeasureMesh(guiMesh, i, 1, out long tris, out long verts);
                into.Add(new FrameBuilder.DrawItem
                {
                    Mesh = mesh,
                    Submesh = i,
                    Triangles = tris,
                    Vertices = verts,
                    Material = material,
                    Model = b.Kind == Kind.Rounded ? flip * b.ToScreen : Matrix4x4.identity,
                    Color = Color.white,
                    MainTexture = TextureHandles.Of(b.Texture),
                    Clip = new Rect(b.Clip.x, height - b.Clip.yMax, b.Clip.width, b.Clip.height),
                    ClipEnabled = !b.Unclipped,
                    GammaImgui = linear,
                    Properties = b.Properties,
                    Queue = material.renderQueue,
                    Sequence = FrameBuilder.NextSequence(),
                });
            }
        }
    }

    /// <summary>
    /// Runs OnGUI as Unity does: each of the frame's input events at PreUpdate, every behaviour's
    /// Layout first, then the event from the lowest GUI.depth up until a behaviour uses it (the rest
    /// get no call: tests/projects/guiinput); after the scene
    /// renders, every behaviour's Layout in the order the behaviours were enabled, whatever their
    /// depths, then their Repaints in the reverse order, the higher depth first (a lower depth
    /// draws on top). Each call starts with GUI.depth 1 and leaves 1 behind; the depth a call ends
    /// with is its behaviour's (measured: tests/projects/guidepth, tests/projects/imguicontrolids
    /// order). Its draws go on top of the frame.
    /// </summary>
    internal static class GuiDispatch
    {
        static readonly Dictionary<MonoBehaviour, int> s_Depth = new Dictionary<MonoBehaviour, int>(ReferenceEqualityComparer.Instance);
        static readonly List<MonoBehaviour> s_Order = new List<MonoBehaviour>();
        static bool s_AtlasRebuilt;
        static bool s_Registered;

        /// <summary>Whether the pointer is over the game view (hover states need it).</summary>
        internal static bool MouseInView => true;

        internal static void EnsureRegistered()
        {
            if (s_Registered) return;
            s_Registered = true;
            Font.textureRebuilt += _ => s_AtlasRebuilt = true;
        }

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            s_Order.Clear();
            s_RepaintOrder.Clear();
            s_RepaintPosition.Clear();
            s_InputOrder.Clear();
            s_InputPosition.Clear();
            if (s_Depth.Count == 0) return;
            if (oldContext == null)
            {
                s_Depth.Clear();
                return;
            }
            List<MonoBehaviour> stale = null;
            foreach (var mb in s_Depth.Keys)
            {
                if (mb == null || mb.m_Destroyed || GameDomain.BelongsTo(mb.GetType(), oldContext))
                    (stale ??= new List<MonoBehaviour>()).Add(mb);
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                    s_Depth.Remove(stale[i]);
            }
        }

        /// <summary>Whether any active MonoBehaviour currently subscribes to OnGUI.</summary>
        internal static bool HasBehaviours => CollectOrder();

        /// <summary>Runs OnGUI and emits all GUI and interleaved immediate draws directly into the
        /// currently bound overlay target.</summary>
        internal static void RunAndEmit()
        {
            // What OnGUI draws itself (GL, Graphics.DrawTexture) blends in gamma space in a linear
            // project, as IMGUI's own draws do (tests/projects/urpoverlayui imgui: the GL quad).
            FrameBuilder.GammaImgui(QualitySettings.activeColorSpace == ColorSpace.Linear);
            try { RunFrame(); }
            finally
            {
                GuiRender.ReleaseTemporaries();
                FrameBuilder.GammaImgui(false);
            }
        }

        /// <summary>The behaviours that get OnGUI calls now, in their order; false if none.</summary>
        static bool CollectOrder()
        {
            var all = Lifecycle.GuiBehaviours;
            s_Order.Clear();
            if (all.Count == 0) return false;
            foreach (var mb in all)
                if (mb != null && mb.isActiveAndEnabled) s_Order.Add(mb);
            return s_Order.Count > 0;
        }

        static void RunFrame()
        {
            GuiRender.Clear();
            if (!CollectOrder())
            {
                Input.BeginImguiRepaint();
                Input.EndImguiRepaint();
                return;
            }
            GuiRender.Painting = true;
            // The target the pass begins with, once for the frame (a script that leaves another
            // active does not make it the pass's own for later calls).
            GuiRender.PassTarget = RenderTexture.ActiveTarget;
            GuiRender.PassGfxTarget = GfxStream.Current.Color;
            try
            {
                RunFrameCalls();
                GuiRender.FlushPending();
            }
            finally { GuiRender.Painting = false; }
        }

        static void RunFrameCalls()
        {

            // Repaint, back to front. A glyph atlas that grows meanwhile moves earlier glyphs: paint again.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                s_AtlasRebuilt = false;
                GuiRender.Clear();
                var repaint = new Event { type = EventType.Repaint, mousePosition = MousePosition() };
                // Every behaviour's Layout first, in their order, then the Repaints in the reverse
                // order sorted by the depths the Layouts left, the higher first (measured:
                // tests/projects/imguicontrolids order, L main, L second, R second, R main;
                // tests/projects/guidepth repaints, layoutsAsUpdates).
                // Clear GUIUtility.textFieldInput before Repaint and flush Auto IME requests once
                // the pass finishes (matches Unity 6000.0.71f1, tests/projects/linuxime).
                Input.BeginImguiRepaint();
                try
                {
                    foreach (var mb in s_Order)
                    {
                        LoadRepaintMatrices();
                        Layout(mb, repaint);
                    }
                    foreach (var mb in RepaintOrder())
                    {
                        LoadRepaintMatrices();
                        Call(mb, repaint);
                    }
                }
                finally { Input.EndImguiRepaint(); }
                if (!s_AtlasRebuilt) break;
                if (attempt == 0 && GuiRender.FlushedDuringAttempt)
                    Stubs.Ignored("OnGUI dynamic font atlas rebuild after an immediate draw in the same Repaint",
                        "redraws the Repaint over already-flushed draws");
            }
        }

        /// <summary>GL's matrices in a Repaint: the screen's pixels (<see cref="Immediate.LoadScreenPixels"/>).
        /// They stay after the GUI, for the end-of-frame callbacks (tests/projects/framestate
        /// gl.modelview.ongui, matrices.endofframe.gui). Loaded again before each script's Layout
        /// and Repaint (so also between one script's two passes): unmeasured.</summary>
        internal static void LoadRepaintMatrices()
        {
            Immediate.LoadScreenPixels();
            GuiRender.PassProjection = Immediate.Projection;
            GuiRender.PassModelView = Immediate.ModelView;
        }

        /// <summary>The frame's input events, at PreUpdate.IMGUISendQueuedEvents: after the fixed
        /// steps, before the Input System's update and Update (measured,
        /// tests/projects/inputframes). Each event runs every behaviour's Layout first, in their
        /// order, then reaches them from the lowest GUI.depth up (equal depths in their order) until
        /// one uses it: the rest get no call (measured: tests/projects/guiinput).</summary>
        internal static void SendQueuedEvents()
        {
            var events = GuiEvents.Frame;
            if (events.Count == 0 || !CollectOrder()) return;
            for (int i = 0; i < events.Count; i++)
            {
                var e = new Event(events[i]);
                var type = e.rawType;
                foreach (var mb in s_Order)
                    if (mb != null && mb.isActiveAndEnabled) Layout(mb, e);
                foreach (var mb in InputOrder())
                {
                    if (e.rawType == EventType.Used) break;
                    if (mb == null || !mb.isActiveAndEnabled) continue;
                    Call(mb, e);
                }
                if (type == EventType.MouseDown && e.rawType != EventType.Used)
                    GUIUtility.keyboardControl = 0;
                // The measured release keeps explicit capture until its owner releases it.
                if (!Compat.GuiMouseButtonClipMeasured && type == EventType.MouseUp && e.rawType != EventType.Used)
                    GUIUtility.hotControl = 0;
            }
        }

        /// <summary>The Repaints' order: the behaviours' reversed, stably sorted by depth, the
        /// higher first (reused buffers: it runs every frame).</summary>
        static List<MonoBehaviour> RepaintOrder()
        {
            s_RepaintOrder.Clear();
            s_RepaintPosition.Clear();
            for (int i = s_Order.Count - 1; i >= 0; i--)
            {
                s_RepaintPosition[s_Order[i]] = s_RepaintOrder.Count;
                s_RepaintOrder.Add(s_Order[i]);
            }
            s_RepaintOrder.Sort(s_ByDepthDescending);
            return s_RepaintOrder;
        }

        static readonly List<MonoBehaviour> s_RepaintOrder = new List<MonoBehaviour>();
        static readonly Dictionary<MonoBehaviour, int> s_RepaintPosition = new Dictionary<MonoBehaviour, int>(ReferenceEqualityComparer.Instance);
        static readonly Comparison<MonoBehaviour> s_ByDepthDescending = (a, b) =>
        {
            int c = DepthOf(b).CompareTo(DepthOf(a));
            return c != 0 ? c : s_RepaintPosition[a].CompareTo(s_RepaintPosition[b]);
        };

        static int DepthOf(MonoBehaviour mb) => s_Depth.TryGetValue(mb, out int depth) ? depth : GUI.DefaultDepth;

        static Vector2 MousePosition() => new Vector2(Input.s_MousePosition.x, Screen.height - Input.s_MousePosition.y);

        /// <summary>The order an input event reaches the behaviours: theirs, stably sorted by the
        /// depths their Layouts left, the lowest first (reused buffers).</summary>
        static List<MonoBehaviour> InputOrder()
        {
            s_InputOrder.Clear();
            s_InputPosition.Clear();
            foreach (var mb in s_Order)
            {
                s_InputPosition[mb] = s_InputOrder.Count;
                s_InputOrder.Add(mb);
            }
            s_InputOrder.Sort(s_ByDepthAscending);
            return s_InputOrder;
        }

        static readonly List<MonoBehaviour> s_InputOrder = new List<MonoBehaviour>();
        static readonly Dictionary<MonoBehaviour, int> s_InputPosition = new Dictionary<MonoBehaviour, int>(ReferenceEqualityComparer.Instance);
        static readonly Comparison<MonoBehaviour> s_ByDepthAscending = (a, b) =>
        {
            int c = DepthOf(a).CompareTo(DepthOf(b));
            return c != 0 ? c : s_InputPosition[a].CompareTo(s_InputPosition[b]);
        };

        /// <summary>One OnGUI call for an event; the Layouts run before it (<see cref="RunFrame"/>,
        /// <see cref="SendQueuedEvents"/>).</summary>
        static void Call(MonoBehaviour mb, Event e)
        {
            var onGui = ScriptMessages.For(mb.GetType()).OnGUI;
            if (onGui == null) return;
            Invoke(mb, onGui, mb.GetInstanceID(), e, mb.useGUILayout);
        }

        /// <summary>The Layout pass of a behaviour that uses GUILayout, for the event that follows
        /// (no enabled check: a behaviour gets its Layout and Repaint as a pair, as before).</summary>
        static void Layout(MonoBehaviour mb, Event e)
        {
            if (!mb.useGUILayout) return;
            var onGui = ScriptMessages.For(mb.GetType()).OnGUI;
            if (onGui == null) return;
            Invoke(mb, onGui, mb.GetInstanceID(), new Event(e) { type = EventType.Layout }, useLayout: true);
        }

        static void Invoke(MonoBehaviour mb, Action<MonoBehaviour> onGui, int id, Event e, bool useLayout)
        {
            var previous = Event.current;
            Event.current = e;
            GUI.depth = GUI.DefaultDepth;
            GUIUtility.BeginGUI(0, id, useLayout ? 1 : 0);
            try
            {
                GUI.BeginWindows(id);
                onGui(mb);
                GUI.EndWindows(id);
                GUIUtility.EndGUI(useLayout ? 1 : 0);
            }
            catch (Exception ex)
            {
                if (!GUIUtility.IsExitGUIException(ex))
                    Debug.LogException(ex, mb);
                GUIUtility.EndGUIAfterException();
            }
            finally
            {
                Event.current = previous;
                // The behaviour's depth is what its call leaves; outside OnGUI it reads 1 again.
                s_Depth[mb] = GUI.depth;
                GUI.depth = GUI.DefaultDepth;
            }
        }
    }
}
