using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>
    /// A sprite mask: it draws nothing itself; renderers with a mask interaction are drawn through
    /// the stencil the masks covering them write (<see cref="SpriteMasking"/>).
    /// </summary>
    [ClassId(331)]
    [global::UnityEngine.@RejectDragAndDropMaterial] public sealed partial class SpriteMask : Renderer
    {
        internal Sprite m_Sprite;
        internal float m_MaskAlphaCutoff = 0.2f;
        internal bool m_IsCustomRangeActive;
        internal int m_FrontSortingLayerID;
        internal int m_FrontSortingOrder;
        internal int m_BackSortingLayerID;
        internal int m_BackSortingOrder;
        SpriteSortPoint m_SpriteSortPoint;
        internal MaskSource m_MaskSource;

        public SpriteMask() { }

        public enum MaskSource
        {
            Sprite = 0,
            SupportedRenderers = 1,
        }

        /// <summary>A mask added by a script gets the built-in Sprites-Mask material (measured).</summary>
        internal override void OnAttached()
        {
            base.OnAttached();
            var material = BuiltinObjects.SpritesMask;
            if (material != null) m_Materials = new[] { material };
        }

        public Sprite sprite { get => m_Sprite; set { m_Sprite = value; RenderWorldNative.InvalidateDynamicSync(); } }
        public float alphaCutoff { get => m_MaskAlphaCutoff; set => m_MaskAlphaCutoff = value; }
        public bool isCustomRangeActive { get => m_IsCustomRangeActive; set => m_IsCustomRangeActive = value; }
        public MaskSource maskSource { get => m_MaskSource; set => m_MaskSource = value; }

        /// <summary>The renderer a SupportedRenderers mask takes its shape from: the sprite renderer
        /// beside it.</summary>
        internal Renderer cachedSupportedRenderer => m_GameObject != null ? m_GameObject.GetComponent<SpriteRenderer>() : null;

        // The range setters keep the back from sorting after the front: the back's layer, then its
        // order, are pulled down to the front's (measured: tests/projects/resources mask.range.*).
        public int frontSortingLayerID
        {
            get => m_FrontSortingLayerID;
            set
            {
                m_FrontSortingLayerID = value;
                ClampBack();
            }
        }

        public int frontSortingOrder
        {
            get => m_FrontSortingOrder;
            set
            {
                m_FrontSortingOrder = value;
                ClampBack();
            }
        }

        public int backSortingLayerID
        {
            get => m_BackSortingLayerID;
            set
            {
                m_BackSortingLayerID = value;
                ClampBack();
            }
        }

        public int backSortingOrder
        {
            get => m_BackSortingOrder;
            set
            {
                m_BackSortingOrder = value;
                ClampBack();
            }
        }

        void ClampBack()
        {
            int back = SortingLayer.GetLayerValueFromID(m_BackSortingLayerID), front = SortingLayer.GetLayerValueFromID(m_FrontSortingLayerID);
            if (back > front)
            {
                m_BackSortingLayerID = m_FrontSortingLayerID;
                back = front;
            }
            if (back == front && m_BackSortingOrder > m_FrontSortingOrder) m_BackSortingOrder = m_FrontSortingOrder;
        }

        public SpriteSortPoint spriteSortPoint { get => m_SpriteSortPoint; set => m_SpriteSortPoint = value; }

        /// <summary>The shape the mask writes: its sprite's mesh, or the sprite renderer's beside it.</summary>
        internal bool Shape(out Mesh mesh, out Matrix4x4 model, out Texture texture)
        {
            if (m_MaskSource == MaskSource.SupportedRenderers)
            {
                var source = cachedSupportedRenderer as SpriteRenderer;
                // A sprite drawn without a texture does not mask (unmeasured).
                if (source != null && source.MaskShape(out mesh, out model, out texture) && texture != null) return true;
            }
            else if (m_Sprite != null && m_Sprite.texture != null)
            {
                mesh = m_Sprite.RenderMesh();
                model = transform.localToWorldMatrix;
                texture = m_Sprite.texture;
                return true;
            }
            mesh = null;
            model = default;
            texture = null;
            return false;
        }

        internal override Bounds GetLocalBounds() => m_Sprite != null ? m_Sprite.bounds : new Bounds(Vector3.zero, Vector3.zero);

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReadRendererData(body, resolver);
            var r = body.Ref("m_Sprite");
            m_Sprite = r.IsNull ? null : resolver.Resolve(r, typeof(Sprite)) as Sprite;
            m_MaskAlphaCutoff = body.Float("m_MaskAlphaCutoff", 0.2f);
            m_IsCustomRangeActive = body.Bool("m_IsCustomRangeActive");
            m_FrontSortingLayerID = body.Int("m_FrontSortingLayerID");
            m_FrontSortingOrder = body.Int("m_FrontSortingOrder");
            m_BackSortingLayerID = body.Int("m_BackSortingLayerID");
            m_BackSortingOrder = body.Int("m_BackSortingOrder");
            m_SpriteSortPoint = (SpriteSortPoint)body.Int("m_SpriteSortPoint");
            m_MaskSource = (MaskSource)body.Int("m_MaskSource");
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (SpriteMask)source;
            CopyRendererData(s, remap);
            m_Sprite = s.m_Sprite;
            m_MaskAlphaCutoff = s.m_MaskAlphaCutoff;
            m_IsCustomRangeActive = s.m_IsCustomRangeActive;
            m_FrontSortingLayerID = s.m_FrontSortingLayerID;
            m_FrontSortingOrder = s.m_FrontSortingOrder;
            m_BackSortingLayerID = s.m_BackSortingLayerID;
            m_BackSortingOrder = s.m_BackSortingOrder;
            m_SpriteSortPoint = s.m_SpriteSortPoint;
            m_MaskSource = s.m_MaskSource;
        }
    }
}

namespace UnityEngine
{
    /// <summary>What the 2D renderer asks about the masks (whether a layer batch needs the stencil).</summary>
    internal static partial class SpriteMaskUtility
    {
        /// <summary>Whether an enabled mask lies in (or, with a custom range, reaches into) a
        /// sorting layer range.</summary>
        internal static bool HasSpriteMaskInLayerRange(UnityEngine.Rendering.SortingLayerRange range)
        {
            var masks = RenderRegistry.Renderers.SpriteMasks;
            for (int i = 0; i < masks.Count; i++)
            {
                var mask = masks[i];
                if (!mask || !mask.m_Enabled || !mask.gameObject.activeInHierarchy) continue;
                int low, high;
                if (mask.m_IsCustomRangeActive)
                {
                    low = SortingLayer.GetLayerValueFromID(mask.m_BackSortingLayerID);
                    high = SortingLayer.GetLayerValueFromID(mask.m_FrontSortingLayerID);
                }
                else low = high = SortingLayer.GetLayerValueFromID(mask.m_SortingLayerID);
                if (high >= range.lowerBound && low <= range.upperBound) return true;
            }
            return false;
        }
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;

    /// <summary>The dispatch stage proven by the emitting call site, never ambient camera state.
    /// Untagged draws keep the existing mask behavior.</summary>
    internal enum RenderDispatchContext
    {
        Unknown,
        BuiltinForwardOpaque,
        SrpOpaque,
        NoSpriteMasking,
    }

    /// <summary>
    /// Sprite masks as Unity draws them (measured: tests/projects/resources mask_*): a mask writes the
    /// stencil over the stretch of the draw order its range covers, within its sorting group (none:
    /// every draw; its innermost group: that group's draws, nested groups included). Without a
    /// custom range it covers the whole stretch; with one, the draws after its back and up to its
    /// front (at the root a draw tying with the back or the front comes before the mask's own draw,
    /// in a group the order the renderers were turned on decides). A renderer with a mask
    /// interaction is drawn inside (stencil 1 or more) or outside (0) the masks covering its place.
    /// Before such a draw the stencil is brought to exactly those masks: masks that left are drawn
    /// again decrementing it, masks that joined incrementing it (with the mask material, its alpha
    /// cutoff discarding pixels, nothing written but the stencil).
    /// </summary>
    internal static class SpriteMasking
    {
        struct MaskInfo
        {
            internal SpriteMask Mask;
            internal FrameBuilder.SortLevel[] Groups;
            internal float Distance;
            internal int Index;
            internal bool Custom;
            internal int BackLayer, BackOrder, FrontLayer, FrontOrder;
        }

        static Camera s_Camera;
        static FrameBuilder.CameraContext s_Context;
        static readonly List<MaskInfo> s_EmptyMasks = new List<MaskInfo>();
        static readonly List<MaskInfo> s_MasksBuffer = new List<MaskInfo>();
        static List<MaskInfo> s_Masks;
        /// <summary>The masks in each target's stencil.</summary>
        static readonly Dictionary<(ulong, ulong), List<SpriteMask>> s_Stencil = new Dictionary<(ulong, ulong), List<SpriteMask>>();
        static readonly List<SpriteMask> s_Wanted = new List<SpriteMask>();
        static readonly int s_CutoffId = Shader.PropertyToID("_Cutoff");

        /// <summary>A camera (or a renderer list of it) starts drawing: the masks are looked up again.</summary>
        internal static void Begin(Camera camera, FrameBuilder.CameraContext context)
        {
            s_Camera = camera;
            s_Context = context;
            s_Masks = null;
        }

        internal static void NewFrame()
        {
            s_Stencil.Clear();
            s_Masks = null;
        }

        internal static void ClearDomainState()
        {
            s_Camera = null;
            s_Context = null;
            s_Masks = null;
            s_MasksBuffer.Clear();
            s_Stencil.Clear();
            s_Wanted.Clear();
        }

        /// <summary>A target's depth and stencil were cleared.</summary>
        internal static void Cleared(ulong color, ulong depth) => s_Stencil.Remove((color, depth));

        static List<MaskInfo> Masks()
        {
            if (s_Masks != null) return s_Masks;
            var registered = RenderRegistry.Renderers.SpriteMasks;
            if (registered.Count == 0)
            {
                s_Masks = s_EmptyMasks;
                return s_Masks;
            }
            s_MasksBuffer.Clear();
            int cullingMask = s_Camera != null ? s_Camera.cullingMask : -1;
            for (int i = 0; i < registered.Count; i++)
            {
                var mask = registered[i];
                if (!mask || !mask.m_Enabled || !mask.gameObject.activeInHierarchy) continue;
                if ((cullingMask & (1 << mask.gameObject.layer)) == 0) continue;
                s_MasksBuffer.Add(new MaskInfo
                {
                    Mask = mask,
                    Groups = s_Context != null ? FrameBuilder.GroupsOf(mask, s_Context) : null,
                    Distance = s_Context != null ? FrameBuilder.Distance(s_Context, mask.transform.position) : 0f,
                    Index = RenderRegistry.Renderers.IndexOf(mask),
                    Custom = mask.m_IsCustomRangeActive,
                    BackLayer = SortingLayer.GetLayerValueFromID(mask.m_BackSortingLayerID),
                    BackOrder = mask.m_BackSortingOrder,
                    FrontLayer = SortingLayer.GetLayerValueFromID(mask.m_FrontSortingLayerID),
                    FrontOrder = mask.m_FrontSortingOrder,
                });
            }
            s_Masks = s_MasksBuffer.Count == 0 ? s_EmptyMasks : s_MasksBuffer;
            return s_Masks;
        }

        /// <summary>Whether a draw (its sort key at the mask's level) comes after a boundary of the
        /// mask's range.</summary>
        static bool After(int layer, int order, float distance, int index, int boundLayer, int boundOrder, MaskInfo mask, bool root)
        {
            if (layer != boundLayer) return layer > boundLayer;
            if (order != boundOrder) return order > boundOrder;
            if (root) return false;
            if (distance != mask.Distance) return distance < mask.Distance;
            return index > mask.Index;
        }

        static bool Covers(MaskInfo mask, in FrameBuilder.DrawItem item, Renderer renderer)
        {
            int depth = mask.Groups?.Length ?? 0;
            var groups = item.Groups;
            if ((groups?.Length ?? 0) < depth) return false;
            for (int i = 0; i < depth; i++)
                if (groups[i].Id != mask.Groups[i].Id) return false;
            if (!mask.Custom) return true;
            int layer, order, index;
            float distance;
            if (groups != null && groups.Length > depth)
            {
                // A nested group takes part as one unit.
                layer = groups[depth].SortingLayer;
                order = groups[depth].SortingOrder;
                distance = groups[depth].Distance;
                index = int.MaxValue;
            }
            else
            {
                layer = item.SortingLayer;
                order = item.SortingOrder;
                distance = item.Distance;
                index = RenderRegistry.Renderers.IndexOf(renderer);
            }
            bool root = depth == 0;
            return After(layer, order, distance, index, mask.BackLayer, mask.BackOrder, mask, root)
                && !After(layer, order, distance, index, mask.FrontLayer, mask.FrontOrder, mask, root);
        }

        /// <summary>Whether two draws have the exact same covering <see cref="SpriteMask"/> set
        /// (zero-allocation batch boundary check for adjacent masked sprites).</summary>
        internal static bool HasSameCoveringMasks(in FrameBuilder.DrawItem a, Renderer ra, in FrameBuilder.DrawItem b, Renderer rb)
        {
            var masks = Masks();
            for (int i = 0; i < masks.Count; i++)
            {
                var m = masks[i];
                if (!m.Mask) continue;
                if (Covers(m, a, ra) != Covers(m, b, rb)) return false;
            }
            return true;
        }

        /// <summary>Whether any active, visible <see cref="SpriteMask"/> exists for the current camera,
        /// or the current render target still holds stencil marks from an earlier camera pass.</summary>
        internal static bool HasActiveMasks =>
            (RenderRegistry.Renderers.SpriteMaskCount > 0 && Masks().Count > 0) || HasStencilOnCurrentTarget();

        /// <summary>Whether the current render target still holds active <see cref="SpriteMask"/> stencil marks.</summary>
        internal static bool HasStencilOnCurrentTarget()
        {
            if (s_Stencil.Count == 0) return false;
            var state = GfxStream.Current;
            return s_Stencil.TryGetValue((state.Color, state.Depth), out var current) && current.Count > 0;
        }

        static bool CanWriteMask(SpriteMask mask, RenderDispatchContext dispatch)
        {
            if (dispatch == RenderDispatchContext.NoSpriteMasking) return false;
            if (dispatch != RenderDispatchContext.BuiltinForwardOpaque && dispatch != RenderDispatchContext.SrpOpaque) return true;
            var material = mask.sharedMaterial != null ? mask.sharedMaterial : BuiltinObjects.SpritesMask;
            return material == null || material.renderQueue <= (int)RenderQueue.GeometryLast;
        }

        /// <summary>Zero-allocation check whether the current render target's stencil differs from the
        /// masks covering <paramref name="item"/> under <paramref name="dispatch"/>.</summary>
        internal static bool NeedsSync(in FrameBuilder.DrawItem item, Renderer renderer,
            RenderDispatchContext dispatch = RenderDispatchContext.Unknown)
        {
            if (dispatch == RenderDispatchContext.NoSpriteMasking) return false;
            if (RenderRegistry.Renderers.SpriteMaskCount == 0) return HasStencilOnCurrentTarget();
            var masks = Masks();
            if (masks.Count == 0) return HasStencilOnCurrentTarget();
            var state = GfxStream.Current;
            s_Stencil.TryGetValue((state.Color, state.Depth), out var current);
            int currentCount = current != null ? current.Count : 0;
            int kept = 0;
            for (int i = 0; i < masks.Count; i++)
            {
                var info = masks[i];
                if (!info.Mask || !Covers(info, item, renderer)) continue;
                bool inCurrent = current != null && current.Contains(info.Mask);
                if (inCurrent)
                    kept++;
                else if (CanWriteMask(info.Mask, dispatch))
                    return true;
            }
            return kept != currentCount;
        }

        /// <summary>Before a draw of a renderer with a mask interaction (or a renderer in a scene with
        /// active masks whose shader may test the stencil directly): brings the stencil to the masks
        /// covering it and, when <see cref="Renderer.MaskInteraction"/> is active, sets the stencil
        /// test override; returns the override to put back after.</summary>
        internal static RenderStateBlock? Before(in FrameBuilder.DrawItem item, Renderer renderer,
            RenderDispatchContext dispatch = RenderDispatchContext.Unknown)
        {
            var interaction = renderer.MaskInteraction;
            s_Wanted.Clear();
            foreach (var mask in Masks())
                if (mask.Mask && Covers(mask, item, renderer)) s_Wanted.Add(mask.Mask);
            var state = GfxStream.Current;
            var key = (state.Color, state.Depth);
            if (!s_Stencil.TryGetValue(key, out var current)) s_Stencil[key] = current = new List<SpriteMask>();
            var previous = GfxStream.CurrentOverride;
            bool changedStencil = false;
            for (int i = current.Count - 1; i >= 0; i--)
            {
                if (s_Wanted.Contains(current[i])) continue;
                if (DrawMask(current[i], StencilOp.DecrementSaturate)) changedStencil = true;
                current.RemoveAt(i);
            }
            foreach (var mask in s_Wanted)
            {
                if (current.Contains(mask)) continue;
                // Only exclude NEW writes. A later-queue mask already in this target's stencil
                // (for example from an explicit draw) still follows the range/group reconciliation
                // above. Filtering s_Wanted would wrongly decrement that existing contribution.
                if (!CanWriteMask(mask, dispatch)) continue;
                if (DrawMask(mask, StencilOp.IncrementSaturate)) changedStencil = true;
                current.Add(mask);
            }
            if (interaction == SpriteMaskInteraction.None)
            {
                if (changedStencil) GfxStream.StateOverride(previous);
                return previous;
            }
            var block = previous ?? new RenderStateBlock(RenderStateMask.Nothing);
            block.mask |= RenderStateMask.Stencil;
            block.stencilReference = 1;
            block.stencilState = new StencilState(true, 255, 0,
                interaction == SpriteMaskInteraction.VisibleInsideMask ? CompareFunction.LessEqual : CompareFunction.Greater,
                StencilOp.Keep, StencilOp.Keep, StencilOp.Keep);
            GfxStream.StateOverride(block);
            return previous;
        }
        /// <summary>After the draw: the state override before it.</summary>
        internal static void After(RenderStateBlock? previous) => GfxStream.StateOverride(previous);

        static readonly Dictionary<int, object> s_MaskProperties = new Dictionary<int, object>();

        static bool DrawMask(SpriteMask mask, StencilOp op)
        {
            if (!mask || !mask.Shape(out var mesh, out var model, out var texture)) return false;
            var material = mask.sharedMaterial != null ? mask.sharedMaterial : BuiltinObjects.SpritesMask;
            if (material == null) return false;
            ulong meshHandle = mesh.Sync();
            ulong materialHandle = material.Sync();
            ulong textureHandle = TextureHandles.Of(texture);
            GfxStream.StateOverride(new RenderStateBlock(RenderStateMask.Stencil)
            {
                stencilReference = 1,
                stencilState = new StencilState(true, 255, 255, CompareFunction.Always, op, StencilOp.Keep, StencilOp.Keep),
            });
            s_MaskProperties.Clear();
            s_MaskProperties[s_CutoffId] = mask.m_MaskAlphaCutoff;
            Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(mesh, 0);
            GfxStream.Draw(meshHandle, 0, materialHandle, 0, model, Color.white, textureHandle, null, s_MaskProperties);
            return true;
        }
    }
}
