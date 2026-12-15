using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.UIElements;

namespace Unbound.UIElements
{
    /// <summary>
    /// Builds a panel's geometry as Unity's UI renderer (UIR) does: one vertex stream in panel
    /// space with UIR's per-vertex data (render type, texture id, arc anti-aliasing circles, shader
    /// info ids), split into batches by scissor rectangle and by the eight texture slots of
    /// Hidden/Internal-UIRDefault. Elements draw background, border, then content, then children;
    /// opacity and text settings live in the shader info texture, as UIR keeps them.
    /// </summary>
    internal sealed partial class UaPainter
    {
        internal const int MaxVerticesPerMesh = 0xFFFF;
        internal const int TextureSlots = 8;
        const float UnusedArc = -10000f;

        // UIR's vertex types (UnityUIE.cginc k_VertType*).
        internal const byte VertSolid = 0, VertText = 1, VertTexture = 2, VertDynamicTexture = 3, VertSvgGradient = 4;

        internal enum StencilKind : byte { Draw, PushMask, PopMask }

        /// <summary>Whether the panel uses stencil masks (its batches then test the stencil).</summary>
        internal bool UsesStencil;

        /// <summary>The deepest nesting of stencil masks (UIR's limit; deeper ones clip by rectangle).</summary>
        const int MaxMaskDepth = 7;

        int m_StencilRef;
        StencilKind m_StencilKind;

        internal sealed class Batch
        {
            internal int IndexStart, IndexCount;
            internal RectInt? Scissor;
            /// <summary>The stencil value draws test equal to, and what the batch does to the
            /// stencil: draw (test), push or pop a mask (UIR's stencil masks).</summary>
            internal int StencilRef;
            internal StencilKind Stencil;
            internal readonly Texture[] Textures = new Texture[TextureSlots];
            internal readonly float[] Ids = new float[TextureSlots];
            internal readonly float[] SdfScales = new float[TextureSlots];
            internal readonly float[] Sharpness = new float[TextureSlots];
            internal int TextureCount;
            /// <summary>An ImmediateModeElement's callback in this place (the batch draws no
            /// vertices): its element, whether it is culled outside the target, and the scissor of
            /// the element's clip (none without a clipping ancestor).</summary>
            internal Action Immediate;
            internal VisualElement ImmediateOwner;
            internal bool ImmediateCull;
            internal RectInt? ImmediateScissor;

            internal int SlotOf(Texture t)
            {
                for (int i = 0; i < TextureCount; i++)
                    if (Textures[i] == t) return i;
                return -1;
            }

            internal void Reset()
            {
                IndexStart = 0;
                IndexCount = 0;
                Scissor = null;
                StencilRef = 0;
                Stencil = StencilKind.Draw;
                for (int i = 0; i < TextureCount; i++) Textures[i] = null;
                TextureCount = 0;
                Immediate = null;
                ImmediateOwner = null;
                ImmediateCull = false;
                ImmediateScissor = null;
            }

            internal void CopyFrom(Batch other)
            {
                IndexStart = other.IndexStart;
                IndexCount = other.IndexCount;
                Scissor = other.Scissor;
                StencilRef = other.StencilRef;
                Stencil = other.Stencil;
                for (int i = 0; i < other.TextureCount; i++)
                {
                    Textures[i] = other.Textures[i];
                    Ids[i] = other.Ids[i];
                    SdfScales[i] = other.SdfScales[i];
                    Sharpness[i] = other.Sharpness[i];
                }
                for (int i = other.TextureCount; i < TextureCount; i++) Textures[i] = null;
                TextureCount = other.TextureCount;
                Immediate = other.Immediate;
                ImmediateOwner = other.ImmediateOwner;
                ImmediateCull = other.ImmediateCull;
                ImmediateScissor = other.ImmediateScissor;
            }
        }

        internal readonly List<Vector3> Positions = new List<Vector3>();
        internal readonly List<Color32> Colors = new List<Color32>();
        internal readonly List<Vector4>[] Uvs = new List<Vector4>[8];
        internal readonly List<int> Indices = new List<int>();
        internal readonly List<Batch> Batches = new List<Batch>();
        readonly List<Batch> m_BatchPool = new List<Batch>();
        int m_BatchPoolUsed;

        internal struct SampledTexture
        {
            internal Texture Texture;
            internal bool IsAtlasEntry;
        }
        internal readonly List<SampledTexture> SampledTextures = new List<SampledTexture>();
        readonly Dictionary<Texture, int> m_SampledTextureIndex = new Dictionary<Texture, int>();

        // Shader info: opacity entries (id → opacity) and text settings (id → settings).
        internal readonly List<float> Opacities = new List<float>();
        internal readonly List<UaTextCoreSettings> TextSettings = new List<UaTextCoreSettings>();

        readonly Dictionary<Texture, float> m_TextureIds = new Dictionary<Texture, float>();
        readonly List<NativeArray<Vertex>> m_VertexArrays = new List<NativeArray<Vertex>>();
        readonly List<NativeArray<ushort>> m_IndexArrays = new List<NativeArray<ushort>>();
        /// <summary>A generateVisualContent mesh waiting for the end of its callback: one the game
        /// fills after Allocate (Data), or a copy of Painter2D geometry (Vector), kept in call
        /// order.</summary>
        struct PendingMesh
        {
            public MeshWriteData Data;
            public Texture Texture;
            public UaVectorMesh Vector;
            public MeshCopy Copy;
            /// <summary>A DrawVectorImage call: the image and its placement.</summary>
            public VectorImage Image;
            public Vector2 Offset, Scale;
            public float Degrees;
        }

        /// <summary>A copy of a DrawMesh call's vertices and indices (pooled buffers).</summary>
        sealed class MeshCopy
        {
            public Vertex[] Vertices = new Vertex[64];
            public ushort[] Indices = new ushort[96];
            public int VertexCount, IndexCount;
        }

        readonly List<PendingMesh> m_PendingUserMeshes = new List<PendingMesh>();
        readonly List<UaVectorMesh> m_VectorPool = new List<UaVectorMesh>();
        readonly List<MeshCopy> m_CopyPool = new List<MeshCopy>();
        int m_VectorPoolUsed, m_CopyPoolUsed;
        readonly MeshGenerationContext m_Context = new MeshGenerationContext();

        // The element being drawn.
        Matrix4x4 m_Matrix = Matrix4x4.identity;
        bool m_Identity = true;
        int m_OpacityId;
        RectInt? m_Scissor;
        /// <summary>The element's clip (UIR's worldClip) while its content is drawn.</summary>
        Rect? m_Clip;
        float m_PixelsPerPoint = 1f;
        float m_ViewportHeight;
        internal UaDynamicAtlas Atlas;
        static readonly HashSet<string> s_Warned = new HashSet<string>();

        internal UaPainter()
        {
            for (int i = 0; i < Uvs.Length; i++) Uvs[i] = new List<Vector4>();
            m_Context.uaPainter = this;
        }

        internal static void WarnOnce(string message)
        {
            if (s_Warned.Add(message)) Debug.LogWarning("UI Toolkit: " + message);
        }

        [ThreadStatic] static UaPainter s_EditorCapture;
        int[] m_CaptureRemap = Array.Empty<int>();

        /// <summary>Captures solid/vector geometry emitted by <paramref name="ve"/>'s
        /// <see cref="VisualElement.generateVisualContent"/> callback (Painter2D strokes/fills,
        /// MeshGenerationContext.Allocate/DrawMesh/DrawVectorImage) in panel coordinates into
        /// <paramref name="positions"/>, <paramref name="colors"/>, and <paramref name="indices"/>.
        /// Skips TextCore glyph quads and textured quads so native text/texture blits render cleanly.</summary>
        internal static bool CaptureGenerateVisualContent(
            VisualElement ve,
            float opacity,
            List<Vector2> positions,
            List<Color32> colors,
            List<int> indices)
        {
            positions.Clear();
            colors.Clear();
            indices.Clear();
            if (ve == null || ve.generateVisualContent == null || opacity <= 0f)
                return false;
            var p = s_EditorCapture ??= new UaPainter();
            p.Clear();
            p.Atlas = null;
            p.m_PixelsPerPoint = ve.panel?.scaledPixelsPerPoint ?? 1f;
            p.m_ViewportHeight = 1024f;
            p.Opacities.Add(1f);
            p.TextSettings.Add(default);
            p.m_Matrix = ve.worldTransform;
            p.m_Identity = p.m_Matrix.isIdentity;
            p.m_OpacityId = 0;
            p.DrawContent(ve);
            p.CloseBatch();
            return CopyCapturedSolidGeometry(p, opacity, positions, colors, indices);
        }

        /// <summary>Captures a <see cref="VectorImage"/> background into solid triangles in panel coordinates.</summary>
        internal static bool CaptureVectorImageBackground(
            VisualElement ve,
            VectorImage image,
            ScaleMode scaleMode,
            Color tint,
            float opacity,
            List<Vector2> positions,
            List<Color32> colors,
            List<int> indices)
        {
            positions.Clear();
            colors.Clear();
            indices.Clear();
            if (ve == null || image == null || opacity <= 0f)
                return false;
            var rect = ve.rect;
            if (rect.width <= 0f || rect.height <= 0f)
                return false;
            var p = s_EditorCapture ??= new UaPainter();
            p.Clear();
            p.Atlas = null;
            p.m_PixelsPerPoint = ve.panel?.scaledPixelsPerPoint ?? 1f;
            p.m_ViewportHeight = 1024f;
            p.Opacities.Add(1f);
            p.TextSettings.Add(default);
            p.m_Matrix = ve.worldTransform;
            p.m_Identity = p.m_Matrix.isIdentity;
            p.m_OpacityId = 0;
            p.DrawVectorImage(rect, new Rect(0f, 0f, 1f, 1f), image, scaleMode, tint);
            p.CloseBatch();
            return CopyCapturedSolidGeometry(p, opacity, positions, colors, indices);
        }

        static bool CopyCapturedSolidGeometry(
            UaPainter p,
            float opacity,
            List<Vector2> positions,
            List<Color32> colors,
            List<int> indices)
        {
            int vCount = p.Positions.Count;
            int iCount = p.Indices.Count;
            if (vCount == 0 || iCount < 3) return false;
            var flagsUv = p.Uvs[3];
            bool anyTextOrTex = false;
            for (int i = 0; i < vCount; i++)
            {
                if (flagsUv[i].x > 0.0001f)
                {
                    anyTextOrTex = true;
                    break;
                }
            }
            if (!anyTextOrTex)
            {
                for (int i = 0; i < vCount; i++)
                {
                    var pos = p.Positions[i];
                    positions.Add(new Vector2(pos.x, pos.y));
                    var c = p.Colors[i];
                    if (opacity < 0.999f) c.a = (byte)Mathf.RoundToInt(c.a * opacity);
                    colors.Add(c);
                }
                for (int i = 0; i + 2 < iCount; i += 3)
                {
                    indices.Add(p.Indices[i]);
                    indices.Add(p.Indices[i + 1]);
                    indices.Add(p.Indices[i + 2]);
                }
                return indices.Count >= 3;
            }
            // Filter out non-solid (text/texture) triangles while keeping solid Painter2D/VectorImage triangles.
            if (p.m_CaptureRemap.Length < vCount)
                p.m_CaptureRemap = new int[Math.Max(vCount, p.m_CaptureRemap.Length * 2)];
            var remap = p.m_CaptureRemap;
            Array.Fill(remap, -1, 0, vCount);
            for (int i = 0; i + 2 < iCount; i += 3)
            {
                int a = p.Indices[i], b = p.Indices[i + 1], cIdx = p.Indices[i + 2];
                if (a < 0 || b < 0 || cIdx < 0 || a >= vCount || b >= vCount || cIdx >= vCount) continue;
                if (flagsUv[a].x > 0.0001f || flagsUv[b].x > 0.0001f || flagsUv[cIdx].x > 0.0001f) continue;
                indices.Add(MapVertex(p, a, opacity, remap, positions, colors));
                indices.Add(MapVertex(p, b, opacity, remap, positions, colors));
                indices.Add(MapVertex(p, cIdx, opacity, remap, positions, colors));
            }
            return indices.Count >= 3;
        }

        static int MapVertex(UaPainter p, int src, float opacity, int[] remap, List<Vector2> positions, List<Color32> colors)
        {
            int dst = remap[src];
            if (dst >= 0) return dst;
            dst = positions.Count;
            remap[src] = dst;
            var pos = p.Positions[src];
            positions.Add(new Vector2(pos.x, pos.y));
            var c = p.Colors[src];
            if (opacity < 0.999f) c.a = (byte)Mathf.RoundToInt(c.a * opacity);
            colors.Add(c);
            return dst;
        }

        // ------------------------------------------------------------------ the tree

        /// <summary>Paints a panel's tree; <paramref name="viewportHeight"/> is the target's height in
        /// pixels (scissor rectangles count from its bottom).</summary>
        internal void Paint(BaseVisualElementPanel panel, float viewportHeight)
        {
            Clear();
            Atlas = null;
            if (Unbound.Runtime.Compat.DynamicPanelAtlasMeasured)
            {
                Atlas = panel.uaAtlas ??= new UaDynamicAtlas(panel);
                Atlas.Configure((panel.ownerObject as PanelSettings)?.dynamicAtlasSettings ?? UaDynamicAtlas.DefaultSettings);
            }
            m_PixelsPerPoint = panel.scaledPixelsPerPoint;
            m_ViewportHeight = viewportHeight;
            Opacities.Add(1f);
            TextSettings.Add(default);
            PaintElement(panel.visualTree, 1f, null);
            CloseBatch();
        }

        void Clear()
        {
            Positions.Clear();
            Colors.Clear();
            foreach (var uv in Uvs) uv.Clear();
            Indices.Clear();
            for (int i = 0; i < Batches.Count; i++) Batches[i].Reset();
            Batches.Clear();
            m_BatchPoolUsed = 0;
            SampledTextures.Clear();
            m_SampledTextureIndex.Clear();
            Opacities.Clear();
            TextSettings.Clear();
            m_TextureIds.Clear();
            foreach (var a in m_VertexArrays) a.Dispose();
            foreach (var a in m_IndexArrays) a.Dispose();
            m_VertexArrays.Clear();
            m_IndexArrays.Clear();
            m_Scissor = null;
            m_Clip = null;
            m_StencilRef = 0;
            m_StencilKind = StencilKind.Draw;
            UsesStencil = false;
            ClearGradients();
        }

        void PaintElement(VisualElement ve, float parentOpacity, Rect? parentClip)
        {
            var style = ve.computedValues;
            if (style.display == DisplayStyle.None || ve.disableRendering)
            {
                if (Atlas != null) ReleaseAtlasTree(ve);
                return;
            }
            float opacity = parentOpacity * Mathf.Clamp01(style.opacity);
            // A fully transparent subtree draws nothing, but its ImmediateModeElements are called (they
            // draw with GL, which UI opacity does not affect), as in Unity (tests/projects/uitkimmediate
            // transparent, underTransparent). They reach their callback through generateVisualContent,
            // so the subtree's content is generated alike (its other callbacks, its text).
            bool callbacksOnly = opacity <= 0f;

            var savedScissor = m_Scissor;
            var worldMatrix = ve.worldTransform;
            bool worldIdentity = worldMatrix.isIdentity;
            m_Matrix = worldMatrix;
            m_Identity = worldIdentity;
            m_OpacityId = callbacksOnly ? 0 : OpacityId(opacity);

            var geometry = Geometry(ve, style);
            if (!callbacksOnly) Replay(geometry.Visuals);

            // Overflow clipping (UIR's worldClip: the padding box, or the content box, inside the
            // parent's clip): rounded rectangles and vector image backgrounds by a stencil mask,
            // others by scissor.
            Rect? clip = parentClip;
            bool masked = false;
            var savedStencil = m_StencilRef;
            if (style.overflow != OverflowInternal.Visible)
            {
                var r = SubtractBorderPadding(ve, style, ve.worldBound);
                clip = parentClip.HasValue ? Intersect(r, parentClip.Value) : r;
                if (!callbacksOnly && (HasRadius(ve, style) || style.backgroundImage.vectorImage != null) && m_StencilRef < MaxMaskDepth)
                {
                    masked = true;
                    UsesStencil = true;
                    m_StencilKind = StencilKind.PushMask;
                    DrawElementMask(ve, style, geometry);
                    m_StencilKind = StencilKind.Draw;
                    m_StencilRef++;
                }
                else
                {
                    m_Scissor = ToScissor(clip.Value);
                }
            }

            m_Matrix = worldMatrix;
            m_Identity = worldIdentity;
            m_Clip = clip;
            if (callbacksOnly) ReplayImmediate(geometry.Content);
            else Replay(geometry.Content);

            var children = ve.hierarchy.children;
            for (int i = 0; i < children.Count; i++)
            {
                PaintElement(children[i], opacity, clip);
            }
            if (masked)
            {
                // The mask again, taking its stencil back for what follows.
                m_Matrix = worldMatrix;
                m_Identity = worldIdentity;
                m_StencilKind = StencilKind.PopMask;
                DrawElementMask(ve, style, geometry);
                m_StencilKind = StencilKind.Draw;
            }
            m_StencilRef = savedStencil;
            m_Scissor = savedScissor;
        }

        static void ReleaseAtlasTree(VisualElement element)
        {
            element.uaGeometry?.ReleaseAtlas();
            var children = element.hierarchy.children;
            for (int i = 0; i < children.Count; i++) ReleaseAtlasTree(children[i]);
        }

        void DrawElementMask(VisualElement ve, ComputedValues style, UaRetainedGeometry geometry)
        {
            if (!Unbound.Runtime.Compat.RetainedStencilShapesMeasured)
            {
                DrawStencilMask(ve, style);
                return;
            }
            int opacity = m_OpacityId;
            m_OpacityId = 0;
            if (geometry.Mask != null) Replay(geometry.Mask);
            m_OpacityId = opacity;
        }

        /// <summary>The shape an element clips its content to (DefaultElementBuilder's stencil
        /// mask): its background as drawn when that is a vector image, else its padding box (or
        /// content box) with the corner radii less the borders.</summary>
        void DrawStencilMask(VisualElement ve, ComputedValues s)
        {
            if (s.backgroundImage.vectorImage != null)
            {
                int saved = m_OpacityId;
                m_OpacityId = 0;
                DrawBackground(ve, s);
                m_OpacityId = saved;
                return;
            }
            var layout = ve.layout;
            if (layout.width <= 1e-30f || layout.height <= 1e-30f) return;
            var radii = RadiiOf(ve, s);
            var rs = ve.resolvedStyle;
            float l = rs.borderLeftWidth, t = rs.borderTopWidth, r = rs.borderRightWidth, b = rs.borderBottomWidth;
            radii.topLeft = Vector2.Max(Vector2.zero, radii.topLeft - new Vector2(l, t));
            radii.topRight = Vector2.Max(Vector2.zero, radii.topRight - new Vector2(r, t));
            radii.bottomLeft = Vector2.Max(Vector2.zero, radii.bottomLeft - new Vector2(l, b));
            radii.bottomRight = Vector2.Max(Vector2.zero, radii.bottomRight - new Vector2(r, b));
            var rect = new Rect(l, t, layout.width - l - r, layout.height - t - b);
            if (s.unityOverflowClipBox == OverflowClipBox.ContentBox)
            {
                rect = new Rect(rect.x + rs.paddingLeft, rect.y + rs.paddingTop, rect.width - rs.paddingLeft - rs.paddingRight, rect.height - rs.paddingTop - rs.paddingBottom);
            }
            int opacity = m_OpacityId;
            m_OpacityId = 0;
            DrawRectangle(new RectParams { rect = rect, color = Color.white, uv = new Rect(0, 0, 1, 1), radii = radii });
            m_OpacityId = opacity;
        }

        void DrawContent(VisualElement ve)
        {
            if (ve.generateVisualContent == null) return;
            m_Context.uaElement = ve;
            // Callbacks may draw children through other elements' matrices; keep this element's.
            var matrix = m_Matrix;
            Painter2D.isPainterActive = true;
            try
            {
                ve.generateVisualContent(m_Context);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                m_Context.uaElement = null;
                Painter2D.isPainterActive = false;
            }
            m_Matrix = matrix;
            m_Identity = matrix.isIdentity;
            FlushUserMeshes();
        }

        static Rect SubtractBorderPadding(VisualElement ve, ComputedValues s, Rect world)
        {
            var m = ve.worldTransform;
            float sx = m.m00, sy = m.m11;
            var border = ve.resolvedStyle;
            world.x += border.borderLeftWidth * sx;
            world.y += border.borderTopWidth * sy;
            world.width -= (border.borderLeftWidth + border.borderRightWidth) * sx;
            world.height -= (border.borderTopWidth + border.borderBottomWidth) * sy;
            if (s.unityOverflowClipBox == OverflowClipBox.ContentBox)
            {
                float pl = ve.yogaNode.LayoutPaddingLeft, pr = ve.yogaNode.LayoutPaddingRight;
                float pt = ve.yogaNode.LayoutPaddingTop, pb = ve.yogaNode.LayoutPaddingBottom;
                world.x += pl * sx;
                world.y += pt * sy;
                world.width -= (pl + pr) * sx;
                world.height -= (pt + pb) * sy;
            }
            return world;
        }

        static Rect Intersect(Rect a, Rect b)
        {
            float x = Mathf.Max(a.xMin, b.xMin), x2 = Mathf.Min(a.xMax, b.xMax);
            float y = Mathf.Max(a.yMin, b.yMin), y2 = Mathf.Min(a.yMax, b.yMax);
            return new Rect(x, y, Mathf.Max(x2 - x, 0f), Mathf.Max(y2 - y, 0f));
        }

        /// <summary>A panel rectangle as target pixels from the bottom (UIR's
        /// RectPointsToPixelsAndFlipYAxis).</summary>
        RectInt ToScissor(Rect r) => PointsToPixels(r, m_PixelsPerPoint, m_ViewportHeight);

        internal static RectInt PointsToPixels(Rect r, float pixelsPerPoint, float viewportHeight) => new RectInt(
            Mathf.RoundToInt(r.x * pixelsPerPoint),
            Mathf.RoundToInt(viewportHeight - r.yMax * pixelsPerPoint),
            Mathf.RoundToInt(r.width * pixelsPerPoint),
            Mathf.RoundToInt(r.height * pixelsPerPoint));

        int OpacityId(float opacity)
        {
            if (opacity >= 1f) return 0;
            Opacities.Add(opacity);
            return Opacities.Count - 1;
        }

        // ------------------------------------------------------------------ batches and vertices

        Batch Current => Batches.Count > 0 ? Batches[Batches.Count - 1] : null;

        void CloseBatch()
        {
            var b = Current;
            if (b != null) b.IndexCount = Indices.Count - b.IndexStart;
        }

        Batch RentBatch()
        {
            if (m_BatchPoolUsed == m_BatchPool.Count) m_BatchPool.Add(new Batch());
            var b = m_BatchPool[m_BatchPoolUsed++];
            b.Reset();
            return b;
        }

        internal void ClearTransientReferences()
        {
            for (int i = 0; i < Batches.Count; i++) Batches[i].Reset();
            Batches.Clear();
            m_BatchPoolUsed = 0;
            SampledTextures.Clear();
            m_SampledTextureIndex.Clear();
            m_TextureIds.Clear();
            m_Context.uaElement = null;
            Atlas = null;
            ClearGradients();
        }

        internal void TrackSampledTexture(Texture texture, bool isAtlasEntry)
        {
            if (texture == null) return;
            if (m_SampledTextureIndex.TryGetValue(texture, out int index))
            {
                if (!isAtlasEntry && SampledTextures[index].IsAtlasEntry)
                {
                    var entry = SampledTextures[index];
                    entry.IsAtlasEntry = false;
                    SampledTextures[index] = entry;
                }
                return;
            }
            m_SampledTextureIndex[texture] = SampledTextures.Count;
            SampledTextures.Add(new SampledTexture { Texture = texture, IsAtlasEntry = isAtlasEntry });
        }

        /// <summary>Starts a primitive: the batch it goes into (a new one when the scissor changed
        /// or the texture slots are full) and its texture's id there (0 without one).</summary>
        float Begin(Texture texture, float sdfScale = 0f, float sharpness = 0f, bool atlasEligible = true, bool isAtlasToken = false)
        {
            if (m_Recording != null) return BeginRecorded(texture, sdfScale, sharpness, null, atlasEligible);
            if (texture != null && !isAtlasToken) TrackSampledTexture(texture, isAtlasEntry: false);
            var b = Current;
            bool scissorChanged = b != null && (!SameScissor(b.Scissor, m_Scissor) || b.StencilRef != m_StencilRef || b.Stencil != m_StencilKind);
            bool full = b != null && texture != null && b.SlotOf(texture) < 0 && b.TextureCount == TextureSlots;
            if (b == null || b.Immediate != null || scissorChanged || full)
            {
                CloseBatch();
                b = RentBatch();
                b.IndexStart = Indices.Count;
                b.Scissor = m_Scissor;
                b.StencilRef = m_StencilRef;
                b.Stencil = m_StencilKind;
                Batches.Add(b);
            }
            if (texture == null) return 0f;
            int slot = b.SlotOf(texture);
            if (slot < 0)
            {
                slot = b.TextureCount++;
                b.Textures[slot] = texture;
                if (!m_TextureIds.TryGetValue(texture, out var id)) m_TextureIds[texture] = id = m_TextureIds.Count + 1;
                b.Ids[slot] = id;
                b.SdfScales[slot] = sdfScale;
                b.Sharpness[slot] = sharpness;
            }
            return b.Ids[slot];
        }

        /// <summary>A batch running an ImmediateModeElement's callback, scissored to the clip of the
        /// element being drawn.</summary>
        void Immediate(VisualElement owner, Action callback, bool cull)
        {
            CloseBatch();
            var b = RentBatch();
            b.IndexStart = Indices.Count;
            b.Immediate = callback;
            b.ImmediateOwner = owner;
            b.ImmediateCull = cull;
            b.ImmediateScissor = m_Clip.HasValue ? ToScissor(m_Clip.Value) : (RectInt?)null;
            Batches.Add(b);
        }

        static bool SameScissor(RectInt? a, RectInt? b) =>
            a.HasValue == b.HasValue && (!a.HasValue || a.Value.Equals(b.Value));

        const float Byte = 1f / 255f;

        /// <summary>Adds a vertex given in the element's local space; returns its index.
        /// <paramref name="setting"/> is an SVG gradient vertex's setting index in its image (the
        /// image's first row in the panel's gradient settings is added).</summary>
        int Vertex(Vector2 local, Color32 color, Vector2 uv, byte type, float textureId, Vector4 circle, bool arc, byte dilate = 0, int textSettings = 0, int setting = 0, byte dynamicColor = 0)
        {
            if (m_Recording != null) return RecordVertex(local, color, uv, type, circle, arc, dilate, setting, dynamicColor);
            var p = m_Identity ? new Vector3(local.x, local.y, 0f) : m_Matrix.MultiplyPoint3x4(new Vector3(local.x, local.y, 0f));
            p.z = UnityEngine.UIElements.Vertex.nearZ;
            Positions.Add(p);
            Colors.Add(color);
            int opacityPage = UaShaderInfo.OpacityPage(m_OpacityId), opacityId = UaShaderInfo.InPage(m_OpacityId);
            int textPage = UaShaderInfo.TextPage(textSettings), textId = UaShaderInfo.InPage(textSettings);
            Uvs[0].Add(new Vector4(uv.x, uv.y, 0f, 0f));
            // xformClipPages: the transform page (0, 0) and the clip rect page (1, 0).
            Uvs[1].Add(new Vector4(UaShaderInfo.TransformPage * Byte, 0f, UaShaderInfo.ClipPage * Byte, 0f));
            // ids: transform, clip rect, opacity, text settings.
            Uvs[2].Add(new Vector4(0f, 0f, opacityId * Byte, textId * Byte));
            // flags: render type, text dilation, arc, dynamic color.
            Uvs[3].Add(new Vector4(type * Byte, dilate * Byte, arc ? Byte : 0f, dynamicColor * Byte));
            // opacityColorPages: the opacity page, the text settings page.
            Uvs[4].Add(new Vector4(opacityPage * Byte, 0f, textPage * Byte, 0f));
            if (type == VertSvgGradient)
            {
                // settingIndex: the row as two bytes (row >> 8, row & 0xFF), as UIR packs it. Unity's
                // shader reads them back as high * 255 + low, that is row - (row >> 8): from row 256
                // on an earlier row (as in the Unity 6000.0.71f1 Editor, tests/projects/uitkvector
                // gradient-rows).
                int row = (setting + m_SettingOffset) & 0xFFFF;
                Uvs[5].Add(new Vector4((row >> 8) * Byte, (row & 0xFF) * Byte, 0f, 0f));
            }
            else
            {
                Uvs[5].Add(Vector4.zero);
            }
            Uvs[6].Add(circle);
            Uvs[7].Add(new Vector4(textureId, 0f, 0f, 0f));
            return Positions.Count - 1;
        }

        void Triangle(int a, int b, int c)
        {
            Index(a);
            Index(b);
            Index(c);
        }

        // ------------------------------------------------------------------ user meshes

        internal void AllocateUserMesh(int vertexCount, int indexCount, Texture texture, MeshWriteData data)
        {
            var vertices = new NativeArray<Vertex>(vertexCount, Allocator.Persistent);
            var indices = new NativeArray<ushort>(indexCount, Allocator.Persistent);
            m_VertexArrays.Add(vertices);
            m_IndexArrays.Add(indices);
            data.Reset(vertices, indices);
            m_PendingUserMeshes.Add(new PendingMesh { Data = data, Texture = texture });
        }

        /// <summary>Queues Painter2D geometry behind the meshes the callback allocated before it
        /// (Unity draws a callback's meshes in call order).</summary>
        internal void QueueVectorMesh(UaVectorMesh mesh)
        {
            if (m_VectorPoolUsed == m_VectorPool.Count) m_VectorPool.Add(new UaVectorMesh());
            var copy = m_VectorPool[m_VectorPoolUsed++];
            copy.CopyFrom(mesh);
            m_PendingUserMeshes.Add(new PendingMesh { Vector = copy });
        }

        /// <summary>Queues a copy of a DrawMesh call's mesh behind the callback's earlier meshes.</summary>
        internal void QueueUserMesh(NativeSlice<Vertex> vertices, NativeSlice<ushort> indices, Texture texture)
        {
            if (m_CopyPoolUsed == m_CopyPool.Count) m_CopyPool.Add(new MeshCopy());
            var copy = m_CopyPool[m_CopyPoolUsed++];
            if (copy.Vertices.Length < vertices.Length) copy.Vertices = new Vertex[Math.Max(vertices.Length, copy.Vertices.Length * 2)];
            if (copy.Indices.Length < indices.Length) copy.Indices = new ushort[Math.Max(indices.Length, copy.Indices.Length * 2)];
            for (int i = 0; i < vertices.Length; i++) copy.Vertices[i] = vertices[i];
            for (int i = 0; i < indices.Length; i++) copy.Indices[i] = indices[i];
            copy.VertexCount = vertices.Length;
            copy.IndexCount = indices.Length;
            m_PendingUserMeshes.Add(new PendingMesh { Copy = copy, Texture = texture });
        }

        /// <summary>Queues a MeshGenerationContext.DrawVectorImage call behind the callback's earlier meshes.</summary>
        internal void QueueVectorImage(VectorImage image, Vector2 offset, float degrees, Vector2 scale) =>
            m_PendingUserMeshes.Add(new PendingMesh { Image = image, Offset = offset, Degrees = degrees, Scale = scale });

        void FlushUserMeshes()
        {
            for (int i = 0; i < m_PendingUserMeshes.Count; i++)
            {
                var pending = m_PendingUserMeshes[i];
                if (pending.Vector != null)
                {
                    AddVectorMesh(pending.Vector);
                    continue;
                }
                if (pending.Image != null)
                {
                    DrawVectorImageTransformed(pending.Image, pending.Offset, pending.Degrees, pending.Scale);
                    continue;
                }
                float id = Begin(pending.Texture);
                byte type = pending.Texture != null ? VertTexture : VertSolid;
                int first = VertexCount;
                if (pending.Copy != null)
                {
                    var copy = pending.Copy;
                    for (int k = 0; k < copy.VertexCount; k++) UserVertex(copy.Vertices[k], type, id);
                    for (int k = 0; k < copy.IndexCount; k++) Index(first + copy.Indices[k]);
                }
                else
                {
                    var vertices = pending.Data.m_Vertices;
                    var indices = pending.Data.m_Indices;
                    for (int k = 0; k < vertices.Length; k++) UserVertex(vertices[k], type, id);
                    for (int k = 0; k < indices.Length; k++) Index(first + indices[k]);
                }
            }
            m_PendingUserMeshes.Clear();
            m_VectorPoolUsed = 0;
            m_CopyPoolUsed = 0;
        }

        /// <summary>A vertex of a game-built mesh. UIR evaluates its circles when its flags ask for
        /// it (flags.b, set by Painter2D geometry; vertices built by game code leave it 0).</summary>
        void UserVertex(in Vertex v, byte type, float id)
        {
            bool arc = v.flags.b != 0;
            Vertex(new Vector2(v.position.x, v.position.y), v.tint, v.uv, type, id, arc ? v.circle : new Vector4(UnusedArc, UnusedArc, UnusedArc, UnusedArc), arc);
        }

        /// <summary>Adds Painter2D geometry (solid, with its arc anti-aliasing data), in the
        /// element's local space.</summary>
        internal void AddVectorMesh(UaVectorMesh mesh)
        {
            float id = Begin(null);
            int first = VertexCount;
            var unused = new Vector4(UnusedArc, UnusedArc, UnusedArc, UnusedArc);
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                ref var v = ref mesh.Vertices[i];
                Vertex(v.position, v.tint, Vector2.zero, VertSolid, id, v.arc ? v.circle : unused, v.arc);
            }
            for (int i = 0; i < mesh.IndexCount; i++) Index(first + mesh.Indices[i]);
        }

        // ------------------------------------------------------------------ text

        internal void DrawText(NativeSlice<Vertex> vertices, Texture2D atlas, float sdfScale, float sharpness, UaTextCoreSettings settings)
        {
            if (vertices.Length < 4 || atlas == null) return;
            int textSettings = 0;
            if (m_Recording != null)
            {
                m_HasPendingSettings = !settings.IsDefault;
                m_PendingSettings = settings;
            }
            else if (!settings.IsDefault)
            {
                TextSettings.Add(settings);
                textSettings = TextSettings.Count - 1;
            }
            float id = Begin(atlas, sdfScale, sharpness, false);
            var unused = new Vector4(UnusedArc, UnusedArc, UnusedArc, UnusedArc);
            // A colour (non-Alpha8) atlas is drawn as a textured mesh: the glyphs' own colours times
            // the tint (UIR's raster text of several channels).
            bool textured = atlas.format != TextureFormat.Alpha8;
            for (int q = 0; q + 3 < vertices.Length; q += 4)
            {
                int first = VertexCount;
                for (int k = 0; k < 4; k++)
                {
                    var v = vertices[q + k];
                    if (textured) Vertex(new Vector2(v.position.x, v.position.y), v.tint, v.uv, VertTexture, id, unused, false);
                    else Vertex(new Vector2(v.position.x, v.position.y), v.tint, v.uv, VertText, id, unused, false, v.flags.g, textSettings, 0, v.flags.a);
                }
                Triangle(first, first + 1, first + 2);
                Triangle(first + 2, first + 3, first);
            }
        }
    }
}
