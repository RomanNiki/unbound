using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>
    /// A reflection probe: the cubemap the renderers inside its box reflect instead of the default
    /// reflection. Custom probes reflect their texture, baked ones the cubemap the scene's
    /// lighting data gives them (an unbaked one is left out), realtime ones the cube they render
    /// (black until then; ReflectionProbe.Realtime.cs). Which probes a renderer uses was
    /// measured on the 6000.0 Editor, see <see cref="Closest"/>.
    /// </summary>
    [ClassId(215)]
    public sealed partial class ReflectionProbe : Behaviour
    {
        internal static readonly List<ReflectionProbe> s_Enabled = new List<ReflectionProbe>();

        /// <summary>The enabled probes in the order a render pipeline's culling lists them before
        /// sorting: by enabling, a disabled probe's place taken by the last one (measured:
        /// tests/projects/reflprobecull sort.None.reenabled). Which order the renderers' own probe
        /// choice follows after a probe is disabled is unmeasured: it keeps <see cref="s_Enabled"/>.</summary>
        internal static readonly List<ReflectionProbe> s_CullOrder = new List<ReflectionProbe>();

        ReflectionProbeType m_Type;
        ReflectionProbeMode m_Mode = ReflectionProbeMode.Baked;
        ReflectionProbeRefreshMode m_RefreshMode;
        ReflectionProbeTimeSlicingMode m_TimeSlicingMode;
        int m_Resolution = 128;
        Vector3 m_BoxSize = new Vector3(10f, 10f, 10f);
        Vector3 m_BoxOffset;
        float m_NearClip = 0.3f;
        float m_FarClip = 1000f;
        float m_ShadowDistance = 100f;
        ReflectionProbeClearFlags m_ClearFlags = ReflectionProbeClearFlags.Skybox;
        Color m_BackgroundColor = new Color(0.19215687f, 0.3019608f, 0.4745098f, 0f);
        int m_CullingMask = -1;
        float m_Intensity = 1f;
        float m_BlendDistance = 1f;
        bool m_Hdr = true;
        bool m_BoxProjection;
        bool m_RenderDynamicObjects;
        int m_Importance = 1;
        Texture m_CustomBakedTexture;
        Texture m_BakedTexture;

        public ReflectionProbe() { }

        [global::System.@ObsoleteAttribute("type property has been deprecated. Starting with Unity 5.4, the only supported reflection probe type is Cube.", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] public ReflectionProbeType type { get => m_Type; set => m_Type = value; }
        public ReflectionProbeMode mode { get => m_Mode; set => m_Mode = value; }
        public ReflectionProbeRefreshMode refreshMode { get => m_RefreshMode; set => m_RefreshMode = value; }
        public ReflectionProbeTimeSlicingMode timeSlicingMode { get => m_TimeSlicingMode; set => m_TimeSlicingMode = value; }
        public int resolution { get => m_Resolution; set => m_Resolution = value; }
        public Vector3 size { get => m_BoxSize; set => m_BoxSize = value; }
        public Vector3 center { get => m_BoxOffset; set => m_BoxOffset = value; }
        public float nearClipPlane { get => m_NearClip; set => m_NearClip = value; }
        public float farClipPlane { get => m_FarClip; set => m_FarClip = value; }
        public float shadowDistance { get => m_ShadowDistance; set => m_ShadowDistance = value; }
        public ReflectionProbeClearFlags clearFlags { get => m_ClearFlags; set => m_ClearFlags = value; }
        public Color backgroundColor { get => m_BackgroundColor; set => m_BackgroundColor = value; }
        public int cullingMask { get => m_CullingMask; set => m_CullingMask = value; }
        public float intensity { get => m_Intensity; set => m_Intensity = value; }
        public float blendDistance { get => m_BlendDistance; set => m_BlendDistance = value; }
        public bool hdr { get => m_Hdr; set => m_Hdr = value; }
        public bool boxProjection { get => m_BoxProjection; set => m_BoxProjection = value; }
        public bool renderDynamicObjects { get => m_RenderDynamicObjects; set => m_RenderDynamicObjects = value; }
        public int importance { get => m_Importance; set => m_Importance = value; }
        /// <summary>A custom probe's cubemap: renderers reflect it from the next frame on (in the
        /// frame it is set they reflect black; measured: tests/projects/builtinfx
        /// probe_blend_distance_now).</summary>
        public Texture customBakedTexture
        {
            get => m_CustomBakedTexture;
            set
            {
                m_CustomBakedTexture = value;
                m_CustomFrame = Time.frameCount;
            }
        }
        int m_CustomFrame = -1;
        public Texture bakedTexture { get => m_BakedTexture; set => m_BakedTexture = value; }
        /// <summary>The cubemap the probe gives: the custom texture of a custom probe, the baked one
        /// of a baked probe, what a realtime probe last rendered into (its own cube or the one
        /// RenderProbe was given).</summary>
        public Texture texture => m_Mode == ReflectionProbeMode.Custom ? m_CustomBakedTexture
            : m_Mode == ReflectionProbeMode.Realtime ? (Texture)m_RenderTarget ?? realtimeTexture : m_BakedTexture;

        /// <summary>The box in world space: the probe's position plus <see cref="center"/>, the
        /// probe's rotation and scale ignored (measured).</summary>
        public Bounds bounds => new Bounds(transform.position + m_BoxOffset, m_BoxSize);

        /// <summary>What places a probe for the renderers: its position, box, importance, blend
        /// distance and box projection.</summary>
        internal struct Placement
        {
            internal Vector3 Position, Offset, Size;
            internal Quaternion Rotation;
            internal int Importance;
            internal float BlendDistance;
            internal bool BoxProjection;

            internal Bounds Bounds => new Bounds(Position + Offset, Size);
        }

        Placement m_Drawn;
        bool m_HasDrawn;

        Placement Live => new Placement
        {
            Position = transform.position,
            Rotation = transform.rotation,
            Offset = m_BoxOffset,
            Size = m_BoxSize,
            Importance = m_Importance,
            BlendDistance = m_BlendDistance,
            BoxProjection = m_BoxProjection,
        };

        /// <summary>The placement rendering uses: the one the frame began with, so a change made
        /// during a frame (in Update, in LateUpdate, by moving the probe) reaches the frame's
        /// renders only from the next frame on, for cameras the player loop renders and for
        /// Camera.Render alike (measured: tests/projects/reflectionprobes loop_*_same keep the old
        /// state, loop_*_next and forward_lag_next take the new one), while
        /// Renderer.GetClosestReflectionProbes answers with the change at once (lag.*). Deferred
        /// shading's probe volumes and a render pipeline's culled probes use it as well
        /// (unmeasured: one rule for every render). A probe enabled during the frame: its live
        /// placement (unmeasured).</summary>
        internal Placement Drawn => m_HasDrawn ? m_Drawn : Live;

        /// <summary>Takes every enabled probe's placement for the frame's forward draws.</summary>
        internal static void BeginFrame()
        {
            foreach (var probe in s_Enabled)
            {
                if (!probe) continue;
                probe.m_Drawn = probe.Live;
                probe.m_HasDrawn = true;
            }
        }

        /// <summary>How shaders decode the texture, scaled by the intensity in the project's
        /// color space (linear projects take the intensity through the sRGB curve, matching the
        /// Unity 6000.0.71f1 Editor).</summary>
        public Vector4 textureHDRDecodeValues
        {
            get
            {
                var decode = DecodeValues(texture);
                decode.x *= QualitySettings.activeColorSpace == ColorSpace.Linear
                    ? Mathf.GammaToLinearSpace(m_Intensity)
                    : m_Intensity;
                return decode;
            }
        }

        /// <summary>What objects outside every probe reflect: the scene's default reflection.</summary>
        public static Texture defaultTexture => RenderSettings.DefaultReflectionTexture;

        /// <summary>How shaders decode it: by how the cubemap stores its radiance
        /// (<see cref="HdrDecode"/>), scaled by the lighting settings' reflection intensity in
        /// the project's color space (linear projects take the intensity through the sRGB curve;
        /// measured for an HDR default reflection that is not RGBM-encoded: tests/projects/indirectspec, reflection
        /// intensity 0.25 gives 0.25 in gamma and 0.05087609 in linear, in this value and in
        /// unity_SpecCube0_HDR).</summary>
        public static Vector4 defaultTextureHDRDecodeValues
        {
            get
            {
                var decode = DecodeValues(defaultTexture);
                float intensity = RenderSettings.reflectionIntensity;
                decode.x *= QualitySettings.activeColorSpace == ColorSpace.Linear ? Mathf.GammaToLinearSpace(intensity) : intensity;
                return decode;
            }
        }

        static Vector4 DecodeValues(Texture texture) => (Vector4)HdrDecode.Of(texture);

        /// <summary>
        /// The probes a renderer reflects and their weights, as the Editor gives them (measured:
        /// tests/projects/reflectionprobes weights.*): every probe whose box touches the renderer's
        /// bounds, by importance (highest first), then by how much of the bounds they hold, then
        /// the box whose centre is nearer the bounds' centre, then the earlier enabled. One probe:
        /// weight 1. A probe more important than the next: the share of the bounds inside it, the
        /// next the rest. Equally important probes share by what they hold. Only the first two
        /// blend; any further probe is listed with weight 0. None with usage Off.
        /// </summary>
        internal static void Closest(Renderer renderer, List<ReflectionProbeBlendInfo> into) =>
            Closest(renderer.bounds, renderer.reflectionProbeUsage, into, drawn: false);

        /// <summary>The same with the probes' live placement, or with <paramref name="drawn"/> the
        /// one forward draws use (<see cref="Drawn"/>).</summary>
        internal static void Closest(Bounds bounds, ReflectionProbeUsage usage, List<ReflectionProbeBlendInfo> into, bool drawn)
        {
            into.Clear();
            if (usage == ReflectionProbeUsage.Off || s_Enabled.Count == 0) return;
            var candidates = s_Candidates;
            candidates.Clear();
            var center = bounds.center;
            int order = 0;
            foreach (var probe in s_Enabled)
            {
                order++;
                // A realtime probe counts before it has rendered (it reflects black).
                if (!probe || (probe.texture == null && probe.m_Mode != ReflectionProbeMode.Realtime)) continue;
                var placement = drawn ? probe.Drawn : probe.Live;
                var box = placement.Bounds;
                if (!Touches(box, bounds)) continue;
                candidates.Add((probe, placement.Importance, InsideShare(box, bounds), (box.center - center).sqrMagnitude, order));
            }
            if (candidates.Count == 0) return;
            candidates.Sort(s_ByImportance);
            if (candidates.Count == 1)
            {
                into.Add(new ReflectionProbeBlendInfo { probe = candidates[0].Probe, weight = 1f });
                return;
            }
            var first = candidates[0];
            var second = candidates[1];
            float weight;
            if (first.Importance != second.Importance) weight = first.Inside;
            else weight = first.Inside + second.Inside > 0f ? first.Inside / (first.Inside + second.Inside) : 1f;
            into.Add(new ReflectionProbeBlendInfo { probe = first.Probe, weight = weight });
            into.Add(new ReflectionProbeBlendInfo { probe = second.Probe, weight = 1f - weight });
            for (int i = 2; i < candidates.Count; i++) into.Add(new ReflectionProbeBlendInfo { probe = candidates[i].Probe, weight = 0f });
        }

        static readonly List<(ReflectionProbe Probe, int Importance, float Inside, float Distance, int Order)> s_Candidates =
            new List<(ReflectionProbe, int, float, float, int)>();
        static readonly Comparison<(ReflectionProbe Probe, int Importance, float Inside, float Distance, int Order)> s_ByImportance = (a, b) =>
        {
            int c = b.Importance.CompareTo(a.Importance);
            if (c != 0) return c;
            c = b.Inside.CompareTo(a.Inside);
            if (c != 0) return c;
            c = a.Distance.CompareTo(b.Distance);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        };

        internal static bool Touches(Bounds a, Bounds b) =>
            a.min.x <= b.max.x && a.max.x >= b.min.x && a.min.y <= b.max.y && a.max.y >= b.min.y && a.min.z <= b.max.z && a.max.z >= b.min.z;

        /// <summary>The share of <paramref name="bounds"/> inside <paramref name="box"/> (a flat
        /// side counts as fully inside along that axis when it is).</summary>
        static float InsideShare(Bounds box, Bounds bounds)
        {
            var bMin = bounds.min;
            var bMax = bounds.max;
            var pMin = box.min;
            var pMax = box.max;
            float share = 1f;

            float overlap = Mathf.Min(bMax.x, pMax.x) - Mathf.Max(bMin.x, pMin.x);
            float extent = bMax.x - bMin.x;
            share *= extent <= 0f ? (overlap >= 0f ? 1f : 0f) : Mathf.Clamp01(overlap / extent);

            overlap = Mathf.Min(bMax.y, pMax.y) - Mathf.Max(bMin.y, pMin.y);
            extent = bMax.y - bMin.y;
            share *= extent <= 0f ? (overlap >= 0f ? 1f : 0f) : Mathf.Clamp01(overlap / extent);

            overlap = Mathf.Min(bMax.z, pMax.z) - Mathf.Max(bMin.z, pMin.z);
            extent = bMax.z - bMin.z;
            share *= extent <= 0f ? (overlap >= 0f ? 1f : 0f) : Mathf.Clamp01(overlap / extent);

            return share;
        }

        static readonly int s_Cube0 = Shader.PropertyToID("unity_SpecCube0");
        static readonly int s_Cube1 = Shader.PropertyToID("unity_SpecCube1");
        static readonly int s_Hdr0 = Shader.PropertyToID("unity_SpecCube0_HDR");
        static readonly int s_Hdr1 = Shader.PropertyToID("unity_SpecCube1_HDR");
        static readonly int s_Min0 = Shader.PropertyToID("unity_SpecCube0_BoxMin");
        static readonly int s_Max0 = Shader.PropertyToID("unity_SpecCube0_BoxMax");
        static readonly int s_Pos0 = Shader.PropertyToID("unity_SpecCube0_ProbePosition");
        static readonly int s_Min1 = Shader.PropertyToID("unity_SpecCube1_BoxMin");
        static readonly int s_Max1 = Shader.PropertyToID("unity_SpecCube1_BoxMax");
        static readonly int s_Pos1 = Shader.PropertyToID("unity_SpecCube1_ProbePosition");
        static readonly int[] s_SlotKeys = { s_Cube0, s_Hdr0, s_Min0, s_Max0, s_Pos0, s_Cube1, s_Hdr1, s_Min1, s_Max1, s_Pos1 };
        static readonly List<ReflectionProbeBlendInfo> s_Blend = new List<ReflectionProbeBlendInfo>();

        /// <summary>What the draws' probe values read besides a renderer's bounds and usage, per
        /// enabled probe in order: what <see cref="Closest"/> and <see cref="Set"/> take of it.</summary>
        struct ProbeState
        {
            internal ReflectionProbe Probe;
            internal bool Alive;
            internal ReflectionProbeMode Mode;
            internal bool Pending;
            internal bool Rendering;
            internal Texture Texture;
            internal Vector4 Decode;
            internal Placement Placement;

            internal bool Same(in ProbeState other) =>
                ReferenceEquals(Probe, other.Probe) && Alive == other.Alive && Mode == other.Mode
                && Pending == other.Pending && Rendering == other.Rendering
                && ReferenceEquals(Texture, other.Texture) && FloatBits.Same(Decode, other.Decode)
                && FloatBits.Same(Placement.Position, other.Placement.Position) && FloatBits.Same(Placement.Offset, other.Placement.Offset)
                && FloatBits.Same(Placement.Size, other.Placement.Size) && Placement.Importance == other.Placement.Importance
                && FloatBits.Same(Placement.BlendDistance, other.Placement.BlendDistance) && Placement.BoxProjection == other.Placement.BoxProjection;
        }

        /// <summary>The probe state the renderers' cached values were made from (with the default
        /// reflection), compared value by value (floats by their bits, objects by reference): a
        /// cached value serves only the exact inputs it was made from.</summary>
        static List<ProbeState> s_Snapshot = new List<ProbeState>();
        static List<ProbeState> s_SnapshotScratch = new List<ProbeState>();
        static Texture s_SnapshotDefault;
        static Vector4 s_SnapshotDefaultDecode;
        static long s_SnapshotVersion = 1;
        static bool s_HasSnapshot;
        static bool s_SnapshotPinned;

        /// <summary>Clears cached probe snapshots and scratch lists during Edit-startup domain
        /// reload so destroyed probes or textures cannot pin an unloading collectible domain.</summary>
        internal static void ClearDomainState()
        {
            s_Candidates.Clear();
            s_Blend.Clear();
            s_Snapshot.Clear();
            s_SnapshotScratch.Clear();
            s_SnapshotDefault = null;
            s_HasSnapshot = false;
            s_SnapshotVersion++;
        }

        internal struct SnapshotScope : IDisposable
        {
            readonly bool m_Previous;
            internal SnapshotScope(bool previous) => m_Previous = previous;
            public void Dispose() => s_SnapshotPinned = m_Previous;
        }

        /// <summary>Takes the probe state once for a run of draws during which no script runs (a
        /// renderer list's draws), so that its renderers reuse their cached probe values without
        /// reading every probe again for each draw.</summary>
        internal static SnapshotScope PinSnapshot()
        {
            bool prev = s_SnapshotPinned;
            if (!prev) RefreshSnapshot();
            s_SnapshotPinned = true;
            return new SnapshotScope(prev);
        }

        static void RefreshSnapshot()
        {
            if (s_Enabled.Count == 0) return;
            var states = s_SnapshotScratch;
            states.Clear();
            int frame = Time.frameCount;
            foreach (var probe in s_Enabled)
            {
                if (!probe)
                {
                    states.Add(new ProbeState { Probe = probe });
                    continue;
                }
                states.Add(new ProbeState
                {
                    Probe = probe,
                    Alive = true,
                    Mode = probe.m_Mode,
                    Pending = probe.m_Mode == ReflectionProbeMode.Custom && probe.m_CustomFrame >= frame,
                    Rendering = ReferenceEquals(probe, s_Rendering),
                    Texture = probe.texture,
                    Decode = probe.textureHDRDecodeValues,
                    Placement = probe.Drawn,
                });
            }
            var defaultTex = defaultTexture;
            var defaultDecode = defaultTextureHDRDecodeValues;
            bool same = s_HasSnapshot && states.Count == s_Snapshot.Count && ReferenceEquals(defaultTex, s_SnapshotDefault)
                && FloatBits.Same(defaultDecode, s_SnapshotDefaultDecode);
            for (int i = 0; same && i < states.Count; i++)
                same = states[i].Same(s_Snapshot[i]);
            if (same) return;
            s_SnapshotScratch = s_Snapshot;
            s_Snapshot = states;
            s_SnapshotDefault = defaultTex;
            s_SnapshotDefaultDecode = defaultDecode;
            s_HasSnapshot = true;
            s_SnapshotVersion++;
        }

        /// <summary>Cached reflection probe property values for one renderer, reused while the
        /// scene's probe snapshot, renderer bounds, usage, and pipeline mode stay unchanged.</summary>
        internal sealed class RendererProbeCache
        {
            internal long SnapshotVersion;
            internal Bounds Bounds;
            internal ReflectionProbeUsage Usage;
            internal bool Srp;
            internal bool HasBlend;
            internal readonly object[] Values = new object[10];
            internal Dictionary<int, object> Standalone;
        }

        internal static bool HasEnabledProbes => s_Enabled.Count > 0;

        /// <summary>A renderer's reflection: its probes' cubemaps, decode values, boxes and the
        /// first's weight (unity_SpecCube0_BoxMin.w, what the built-in shaders blend by). Nothing
        /// when it reflects the default reflection (the frame's globals). <paramref name="srp"/>:
        /// laid out as a render pipeline's draws get it (<see cref="ApplySrp"/>).</summary>
        internal static Dictionary<int, object> Apply(Renderer renderer, Dictionary<int, object> properties, bool srp = false)
        {
            bool owned = false;
            return Apply(renderer, properties, ref owned, srp);
        }

        internal static Dictionary<int, object> Apply(Renderer renderer, Dictionary<int, object> properties, ref bool owned, bool srp = false)
        {
            if (renderer == null || s_Enabled.Count == 0) return properties;
            var usage = renderer.reflectionProbeUsage;
            if (usage == ReflectionProbeUsage.Off) return properties;
            if (!s_SnapshotPinned) RefreshSnapshot();
            var bounds = renderer.BoundsFast;
            var cache = renderer.m_ReflectionCache;
            if (cache != null && cache.SnapshotVersion == s_SnapshotVersion && cache.Usage == usage && cache.Srp == srp
                && FloatBits.Same(cache.Bounds.center, bounds.center) && FloatBits.Same(cache.Bounds.extents, bounds.extents))
            {
                if (!cache.HasBlend) return properties;
                if (properties == null)
                {
                    var standalone = cache.Standalone;
                    if (standalone == null)
                    {
                        standalone = new Dictionary<int, object>(10);
                        for (int i = 0; i < 10; i++) standalone[s_SlotKeys[i]] = cache.Values[i];
                        cache.Standalone = standalone;
                    }
                    return standalone;
                }
                var merged = DrawPropertyPool.EnsureMutable(properties, ref owned);
                for (int i = 0; i < 10; i++) merged[s_SlotKeys[i]] = cache.Values[i];
                return merged;
            }
            cache ??= renderer.m_ReflectionCache = new RendererProbeCache();
            cache.SnapshotVersion = s_SnapshotVersion;
            cache.Bounds = bounds;
            cache.Usage = usage;
            cache.Srp = srp;
            cache.Standalone = null;
            // A render pipeline blends by its own setting: Simple samples two probes as well.
            Closest(bounds, srp && usage == ReflectionProbeUsage.Simple ? ReflectionProbeUsage.BlendProbes : usage, s_Blend, drawn: true);
            if (s_Blend.Count == 0)
            {
                cache.HasBlend = false;
                return properties;
            }
            cache.HasBlend = true;
            var boxes = renderer.m_ReflectionBoxes ??= new BoxedVectors(2 * SlotVectors);
            var target = properties == null ? (cache.Standalone = new Dictionary<int, object>(10)) : DrawPropertyPool.EnsureMutable(properties, ref owned);
            if (srp) ApplySrp(target, boxes);
            else ApplyBuiltIn(target, boxes, bounds, usage);
            for (int i = 0; i < 10; i++) cache.Values[i] = target[s_SlotKeys[i]];
            return target;
        }

        /// <summary>Returns true when two renderers resolve to identical reflection probe slot
        /// values (both no-probe, or identical probe handles, HDR decode, box bounds, and blend
        /// weights) without allocating.</summary>
        internal static bool SameProbeBlend(Renderer a, Renderer b, bool srp)
        {
            if (s_Enabled.Count == 0) return true;
            var ua = a.reflectionProbeUsage;
            var ub = b.reflectionProbeUsage;
            if (ua == ReflectionProbeUsage.Off && ub == ReflectionProbeUsage.Off) return true;
            var ca = EnsureRendererCache(a, srp);
            var cb = EnsureRendererCache(b, srp);
            bool ha = ca != null && ca.HasBlend;
            bool hb = cb != null && cb.HasBlend;
            if (!ha && !hb) return true;
            if (ha != hb) return false;
            for (int i = 0; i < 10; i++)
            {
                var va = ca.Values[i];
                var vb = cb.Values[i];
                if (ReferenceEquals(va, vb)) continue;
                if (va is Vector4 v4a && vb is Vector4 v4b)
                {
                    if (!FloatBits.Same(v4a, v4b)) return false;
                }
                else if (!Equals(va, vb))
                {
                    return false;
                }
            }
            return true;
        }

        internal static long SnapshotVersion => s_SnapshotVersion;

        /// <summary>Populates a zero-allocation <see cref="NativeSlotLighting"/>'s reflection probe
        /// fields for <paramref name="renderer"/> using the cached probe blend. Returns <c>false</c>
        /// when <paramref name="renderer"/> has an independent <see cref="Renderer.probeAnchor"/>
        /// that can move without dirtying the renderer's own transform.</summary>
        internal static bool FillNativeSlotReflection(Renderer renderer, bool srp, ref NativeSlotLighting dst)
        {
            if (renderer == null || s_Enabled.Count == 0) return true;
            var usage = renderer.reflectionProbeUsage;
            if (usage == ReflectionProbeUsage.Off) return true;
            if (renderer.probeAnchor != null) return false;
            dst.Flags |= RenderWorldNative.SlotLightUsesProbeBlending;
            var cache = EnsureRendererCache(renderer, srp);
            if (cache == null || !cache.HasBlend) return true;
            dst.Flags |= RenderWorldNative.SlotLightHasReflection;
            dst.SpecCube0 = cache.Values[0] is Texture t0 ? TextureHandles.Of(t0) : 0UL;
            dst.SpecHdr0 = cache.Values[1] is Vector4 h0 ? h0 : default;
            dst.SpecMin0 = cache.Values[2] is Vector4 mn0 ? mn0 : default;
            dst.SpecMax0 = cache.Values[3] is Vector4 mx0 ? mx0 : default;
            dst.SpecPos0 = cache.Values[4] is Vector4 p0 ? p0 : default;
            dst.SpecCube1 = cache.Values[5] is Texture t1 ? TextureHandles.Of(t1) : 0UL;
            dst.SpecHdr1 = cache.Values[6] is Vector4 h1 ? h1 : default;
            dst.SpecMin1 = cache.Values[7] is Vector4 mn1 ? mn1 : default;
            dst.SpecMax1 = cache.Values[8] is Vector4 mx1 ? mx1 : default;
            dst.SpecPos1 = cache.Values[9] is Vector4 p1 ? p1 : default;
            return true;
        }

        static RendererProbeCache EnsureRendererCache(Renderer renderer, bool srp)
        {
            if (renderer == null || s_Enabled.Count == 0) return null;
            var usage = renderer.reflectionProbeUsage;
            if (usage == ReflectionProbeUsage.Off) return null;
            if (!s_SnapshotPinned) RefreshSnapshot();
            var bounds = renderer.BoundsFast;
            var cache = renderer.m_ReflectionCache;
            if (cache != null && cache.SnapshotVersion == s_SnapshotVersion && cache.Usage == usage && cache.Srp == srp
                && FloatBits.Same(cache.Bounds.center, bounds.center) && FloatBits.Same(cache.Bounds.extents, bounds.extents))
                return cache;
            cache ??= renderer.m_ReflectionCache = new RendererProbeCache();
            cache.SnapshotVersion = s_SnapshotVersion;
            cache.Bounds = bounds;
            cache.Usage = usage;
            cache.Srp = srp;
            cache.Standalone = null;
            Closest(bounds, srp && usage == ReflectionProbeUsage.Simple ? ReflectionProbeUsage.BlendProbes : usage, s_Blend, drawn: true);
            if (s_Blend.Count == 0)
            {
                cache.HasBlend = false;
                return cache;
            }
            cache.HasBlend = true;
            var boxes = renderer.m_ReflectionBoxes ??= new BoxedVectors(2 * SlotVectors);
            var target = cache.Standalone = new Dictionary<int, object>(10);
            if (srp) ApplySrp(target, boxes);
            else ApplyBuiltIn(target, boxes, bounds, usage);
            for (int i = 0; i < 10; i++) cache.Values[i] = target[s_SlotKeys[i]];
            return cache;
        }

        /// <summary>The vectors of a slot: decode values, box min and max, position.</summary>
        const int SlotVectors = 4;

        /// <summary>The same for bounds and a probe usage (a Graphics.DrawMesh draw's).
        /// <paramref name="owner"/>: the renderer, which keeps the vectors (both slots) boxed while
        /// they stay the same.</summary>
        internal static Dictionary<int, object> Apply(Bounds bounds, ReflectionProbeUsage usage, Dictionary<int, object> properties, bool srp = false,
            Renderer owner = null)
        {
            bool owned = false;
            return Apply(bounds, usage, properties, ref owned, srp, owner);
        }

        internal static Dictionary<int, object> Apply(Bounds bounds, ReflectionProbeUsage usage, Dictionary<int, object> properties, ref bool owned, bool srp = false,
            Renderer owner = null)
        {
            if (s_Enabled.Count == 0) return properties;
            // A render pipeline blends by its own setting: Simple samples two probes as well.
            Closest(bounds, srp && usage == ReflectionProbeUsage.Simple ? ReflectionProbeUsage.BlendProbes : usage, s_Blend, drawn: true);
            if (s_Blend.Count == 0) return properties;
            properties = DrawPropertyPool.EnsureMutable(properties, ref owned);
            var boxes = owner != null ? owner.m_ReflectionBoxes ??= new BoxedVectors(2 * SlotVectors) : null;
            if (srp) return ApplySrp(properties, boxes);
            return ApplyBuiltIn(properties, boxes, bounds, usage);
        }

        static Dictionary<int, object> ApplyBuiltIn(Dictionary<int, object> properties, BoxedVectors boxes, Bounds bounds, ReflectionProbeUsage usage)
        {
            var first = s_Blend[0].probe;
            var second = s_Blend.Count > 1 ? s_Blend[1].probe : null;
            bool blend = usage != ReflectionProbeUsage.Simple && second != null;
            Set(properties, boxes, 0, first, s_Cube0, s_Hdr0, s_Min0, s_Max0, s_Pos0, blend ? s_Blend[0].weight : 1f, renderer: bounds);
            if (blend) Set(properties, boxes, SlotVectors, second, s_Cube1, s_Hdr1, s_Min1, s_Max1, s_Pos1, 0f, renderer: bounds);
            else Set(properties, boxes, SlotVectors, first, s_Cube1, s_Hdr1, s_Min1, s_Max1, s_Pos1, 0f, renderer: bounds);
            return properties;
        }

        /// <summary>
        /// A render pipeline draw's probes (measured: tests/projects/urp per-object-constants.jsonl,
        /// URP's forward path): each box's w of BoxMax is the probe's blend distance (URP blends
        /// per pixel by it); the first's BoxMin.w its weight as above; the second's BoxMin.w the
        /// sign of the first's importance over it (what URP's shaders read to let the more
        /// important probe dominate). Without a second probe the second slot is the default
        /// reflection over an unbounded box (BoxMin.w 1, BoxMax.w 0).
        /// </summary>
        static Dictionary<int, object> ApplySrp(Dictionary<int, object> properties, BoxedVectors boxes)
        {
            var first = s_Blend[0];
            var firstPlacement = first.probe.Drawn;
            Set(properties, boxes, 0, first.probe, s_Cube0, s_Hdr0, s_Min0, s_Max0, s_Pos0, first.weight, firstPlacement.BlendDistance);
            if (s_Blend.Count > 1)
            {
                var second = s_Blend[1].probe;
                var secondPlacement = second.Drawn;
                float sign = Math.Sign(firstPlacement.Importance - secondPlacement.Importance);
                Set(properties, boxes, SlotVectors, second, s_Cube1, s_Hdr1, s_Min1, s_Max1, s_Pos1, sign, secondPlacement.BlendDistance);
            }
            else SetUnbounded(properties, boxes, SlotVectors, s_Cube1, s_Hdr1, s_Min1, s_Max1, s_Pos1, 1f);
            return properties;
        }

        static object BoxVector(BoxedVectors boxes, int slot, Vector4 value) =>
            boxes != null ? boxes.Box(slot, value) : DrawPropertyPool.Vector4Box(value);

        /// <summary>A slot holding the default reflection over an unbounded box (what a render
        /// pipeline's draws get without a probe; <paramref name="weight"/> is BoxMin.w).</summary>
        static void SetUnbounded(Dictionary<int, object> properties, BoxedVectors boxes, int slot, int cube, int hdr, int min, int max, int position, float weight)
        {
            properties[cube] = defaultTexture;
            properties[hdr] = BoxVector(boxes, slot, defaultTextureHDRDecodeValues);
            properties[min] = BoxVector(boxes, slot + 1, new Vector4(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity, weight));
            properties[max] = BoxVector(boxes, slot + 2, new Vector4(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, 0f));
            properties[position] = BoxVector(boxes, slot + 3, Vector4.zero);
        }

        /// <summary>The cubemap texture bound for a probe during forward or deferred rendering:
        /// <see cref="Black"/> while the probe is capturing its own faces or while a custom probe's
        /// texture is pending, otherwise the probe's texture or <see cref="Black"/>.</summary>
        internal static Texture TextureForDraw(ReflectionProbe probe)
        {
            bool black = ReferenceEquals(probe, s_Rendering)
                || (probe.m_Mode == ReflectionProbeMode.Custom && probe.m_CustomFrame >= Time.frameCount);
            return black ? Black : probe.texture ?? Black;
        }

        /// <summary>A probe's slot. With <paramref name="renderer"/> (the built-in pipeline's
        /// draws), a box-projected probe's box also holds the renderer's bounds (measured:
        /// tests/projects/reflectionprobes forward_box, a floor larger than the probes).</summary>
        static void Set(Dictionary<int, object> properties, BoxedVectors boxes, int slot, ReflectionProbe probe, int cube, int hdr, int min, int max, int position,
            float weight, float maxW = 0f, Bounds? renderer = null)
        {
            var placement = probe.Drawn;
            var box = placement.Bounds;
            if (renderer is Bounds drawn && placement.BoxProjection) box.Encapsulate(drawn);
            properties[cube] = TextureForDraw(probe);
            properties[hdr] = BoxVector(boxes, slot, probe.textureHDRDecodeValues);
            properties[min] = BoxVector(boxes, slot + 1, new Vector4(box.min.x, box.min.y, box.min.z, weight));
            properties[max] = BoxVector(boxes, slot + 2, new Vector4(box.max.x, box.max.y, box.max.z, maxW));
            var p = placement.Position;
            properties[position] = BoxVector(boxes, slot + 3, new Vector4(p.x, p.y, p.z, placement.BoxProjection ? 1f : 0f));
        }

        internal override void OnEngineEnable()
        {
            if (!s_Enabled.Contains(this)) s_Enabled.Add(this);
            if (!s_CullOrder.Contains(this)) s_CullOrder.Add(this);
            if (m_Mode == ReflectionProbeMode.Realtime && m_RefreshMode == ReflectionProbeRefreshMode.OnAwake && !m_Awoken)
            {
                m_Awoken = true;
                m_Pending = true;
            }
        }

        internal override void OnEngineDisable()
        {
            s_Enabled.Remove(this);
            int index = s_CullOrder.IndexOf(this);
            if (index >= 0)
            {
                int last = s_CullOrder.Count - 1;
                s_CullOrder[index] = s_CullOrder[last];
                s_CullOrder.RemoveAt(last);
            }
            m_HasDrawn = false;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Type = (ReflectionProbeType)body.Int("m_Type");
            m_Mode = (ReflectionProbeMode)body.Int("m_Mode");
            m_RefreshMode = (ReflectionProbeRefreshMode)body.Int("m_RefreshMode");
            m_TimeSlicingMode = (ReflectionProbeTimeSlicingMode)body.Int("m_TimeSlicingMode");
            m_Resolution = body.Int("m_Resolution", 128);
            m_BoxSize = body.Vector3("m_BoxSize", m_BoxSize);
            m_BoxOffset = body.Vector3("m_BoxOffset");
            m_NearClip = body.Float("m_NearClip", 0.3f);
            m_FarClip = body.Float("m_FarClip", 1000f);
            m_ShadowDistance = body.Float("m_ShadowDistance", 100f);
            m_ClearFlags = (ReflectionProbeClearFlags)body.Int("m_ClearFlags", 1);
            m_BackgroundColor = body.Color("m_BackGroundColor", m_BackgroundColor);
            m_CullingMask = (int)(body.Get("m_CullingMask")?.Long("m_Bits", -1) ?? -1);
            m_Intensity = body.Float("m_IntensityMultiplier", 1f);
            m_BlendDistance = body.Float("m_BlendDistance", 1f);
            m_Hdr = body.Bool("m_HDR", true);
            m_BoxProjection = body.Bool("m_BoxProjection");
            m_RenderDynamicObjects = body.Bool("m_RenderDynamicObjects");
            m_Importance = body.Int("m_Importance", 1);
            var custom = body.Ref("m_CustomBakedTexture");
            m_CustomBakedTexture = custom.IsNull ? null : resolver.Resolve(custom, typeof(Texture)) as Texture;
            // Baked probes get their cubemaps from the scene's lighting data.
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var o = (ReflectionProbe)source;
            m_Type = o.m_Type;
            m_Mode = o.m_Mode;
            m_RefreshMode = o.m_RefreshMode;
            m_TimeSlicingMode = o.m_TimeSlicingMode;
            m_Resolution = o.m_Resolution;
            m_BoxSize = o.m_BoxSize;
            m_BoxOffset = o.m_BoxOffset;
            m_NearClip = o.m_NearClip;
            m_FarClip = o.m_FarClip;
            m_ShadowDistance = o.m_ShadowDistance;
            m_ClearFlags = o.m_ClearFlags;
            m_BackgroundColor = o.m_BackgroundColor;
            m_CullingMask = o.m_CullingMask;
            m_Intensity = o.m_Intensity;
            m_BlendDistance = o.m_BlendDistance;
            m_Hdr = o.m_Hdr;
            m_BoxProjection = o.m_BoxProjection;
            m_RenderDynamicObjects = o.m_RenderDynamicObjects;
            m_Importance = o.m_Importance;
            m_CustomBakedTexture = remap(o.m_CustomBakedTexture) as Texture;
            m_BakedTexture = remap(o.m_BakedTexture) as Texture;
        }
    }
}
