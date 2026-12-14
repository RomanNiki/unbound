using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>A level of a <see cref="LODGroup"/>: the renderers it draws from a screen-relative
    /// height on.</summary>
    public partial struct LOD
    {
        public float screenRelativeTransitionHeight;
        public float fadeTransitionWidth;
        public Renderer[] renderers;

        public LOD(float screenRelativeTransitionHeight, Renderer[] renderers)
        {
            this.screenRelativeTransitionHeight = screenRelativeTransitionHeight;
            fadeTransitionWidth = 0f;
            this.renderers = renderers;
        }
    }

    /// <summary>
    /// Levels of detail: each camera draws the renderers of one level, the first (from
    /// QualitySettings.maximumLODLevel on) whose reach the camera is within, none past the last.
    /// A level reaches as far as the group's world size (its size times its largest scale) over
    /// the level's transition height; the camera's distance counts times the view's height at
    /// distance 1 (2 tan(fov / 2); for an orthographic camera twice its size, at any distance)
    /// over QualitySettings.lodBias, and a level ends where the two are equal (measured,
    /// tests/projects/lod). In terms of the group's height on screen: a level is drawn while
    /// that height is more than its transition height. Levels switch at once (cross-fades are
    /// not drawn).
    /// </summary>
    [ClassId(205)]
    public partial class LODGroup : Component
    {
        internal Vector3 m_LocalReferencePoint;
        internal float m_Size = 1f;
        internal LODFadeMode m_FadeMode;
        internal bool m_AnimateCrossFading;
        internal bool m_LastLODIsBillboard;
        internal bool m_Enabled = true;
        internal LOD[] m_LODs = Array.Empty<LOD>();
        internal int m_Forced = -1;
        internal int m_NativeLodSlot = -1;
        static float s_CrossFadeAnimationDuration = 0.5f;
        /// <summary>The groups alive, attached to their GameObjects (ObjectDispatcher's transform
        /// tracking reads them).</summary>
        internal static readonly List<LODGroup> s_Live = new List<LODGroup>();

        public LODGroup()
        {
            if (Compat.DefaultConstructorStateMeasured)
                m_LODs = new[] { new LOD(0.6f, Array.Empty<Renderer>()), new LOD(0.3f, Array.Empty<Renderer>()), new LOD(0.1f, Array.Empty<Renderer>()) };
        }

        internal int EnsureNativeSlot()
        {
            if (m_NativeLodSlot >= 0) return m_NativeLodSlot;
            if (!RenderWorldNative.HasNative) return -1;
            uint slot = RenderWorldNative.CreateLodGroup(this);
            m_NativeLodSlot = slot == uint.MaxValue ? -1 : (int)slot;
            return m_NativeLodSlot;
        }

        internal void SyncNativeLod()
        {
            if (m_NativeLodSlot >= 0) RenderWorldNative.UpdateLodGroup(this);
        }

        public Vector3 localReferencePoint { get => m_LocalReferencePoint; set { m_LocalReferencePoint = value; SyncNativeLod(); ObjectDispatch.Changed(this); } }
        public float size { get => m_Size; set { m_Size = value; SyncNativeLod(); ObjectDispatch.Changed(this); } }
        public int lodCount => m_LODs.Length;
        public bool lastLODBillboard { get => m_LastLODIsBillboard; set { m_LastLODIsBillboard = value; ObjectDispatch.Changed(this); } }
        public LODFadeMode fadeMode { get => m_FadeMode; set { m_FadeMode = value; ObjectDispatch.Changed(this); } }
        public bool animateCrossFading { get => m_AnimateCrossFading; set { m_AnimateCrossFading = value; ObjectDispatch.Changed(this); } }

        public bool enabled
        {
            get => m_Enabled;
            set
            {
                m_Enabled = value;
                SyncNativeLod();
                ObjectDispatch.Changed(this);
            }
        }

        public static float crossFadeAnimationDuration
        {
            get => s_CrossFadeAnimationDuration;
            set
            {
                if (value <= 0f) throw new ArgumentOutOfRangeException(nameof(value), "Cross-fade animation duration needs to be greater than zero.");
                s_CrossFadeAnimationDuration = value;
            }
        }

        Transform m_WorldCacheTransform;
        int? m_WorldCacheVersion;
        Vector3 m_WorldCacheLocalRef;
        float m_WorldCacheLocalSize;
        Vector3 m_WorldCacheRef;
        float m_WorldCacheSize;

        static int s_CullPass;
        int m_CachedCullPass;
        int m_CachedCullLevel;

        internal static int NextCullPass() => unchecked(++s_CullPass == 0 ? ++s_CullPass : s_CullPass);

        void EnsureWorldCache()
        {
            var t = m_GameObject.m_Transform;
            int version = t.SyncedVersion;
            if (m_WorldCacheVersion != version || !ReferenceEquals(m_WorldCacheTransform, t)
                || !FloatBits.Same(m_WorldCacheLocalRef, m_LocalReferencePoint)
                || !FloatBits.Same(m_WorldCacheLocalSize, m_Size))
            {
                m_WorldCacheRef = t.TransformPoint(m_LocalReferencePoint);
                var scale = t.lossyScale;
                m_WorldCacheSize = m_Size * Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
                m_WorldCacheTransform = t;
                m_WorldCacheVersion = version;
                m_WorldCacheLocalRef = m_LocalReferencePoint;
                m_WorldCacheLocalSize = m_Size;
            }
        }

        internal Vector3 worldReferencePoint
        {
            get
            {
                EnsureWorldCache();
                return m_WorldCacheRef;
            }
        }

        /// <summary>The group's size in the world: its size times its largest absolute scale.</summary>
        internal float WorldSize
        {
            get
            {
                EnsureWorldCache();
                return m_WorldCacheSize;
            }
        }

        /// <summary>Camera-invariant LOD evaluation parameters hoisted once per camera cull.</summary>
        internal readonly struct CameraLodParams
        {
            internal readonly Vector3 CameraPosition;
            internal readonly float DistanceOrScaleSq;
            internal readonly int MinLevel;
            internal readonly bool Orthographic;

            CameraLodParams(Vector3 cameraPosition, float distanceOrScaleSq, int minLevel, bool orthographic)
            {
                CameraPosition = cameraPosition;
                DistanceOrScaleSq = distanceOrScaleSq;
                MinLevel = minLevel;
                Orthographic = orthographic;
            }

            internal static CameraLodParams For(Camera camera) => For(camera, camera.transform.position);

            /// <summary>The parameters of a camera seen from <paramref name="cameraPosition"/>.</summary>
            internal static CameraLodParams For(Camera camera, Vector3 cameraPosition)
            {
                float bias = QualitySettings.lodBias;
                int minLevel = Math.Max(0, QualitySettings.maximumLODLevel);
                if (camera.orthographic)
                    return new CameraLodParams(default, (camera.orthographicSize + camera.orthographicSize) / bias, minLevel, true);
                float fieldOfView = camera.fieldOfView;
                // Half the field of view in radians (this float order is our choice; the probe's
                // sweeps give the same levels with the plain product).
                float tangent = Mathf.Tan((fieldOfView / 360f + fieldOfView / 360f) * Mathf.PI * 0.5f);
                float scale = (tangent + tangent) / bias;
                return new CameraLodParams(cameraPosition, scale * scale, minLevel, false);
            }
        }

        /// <summary>The forced level as a mask of one bit (0: no level forced).</summary>
        internal byte ForcedMask => m_Forced >= 0 && m_Forced < 8 ? (byte)(1 << m_Forced) : (byte)0;

        /// <summary>The levels that list a renderer, one bit per level (of the first 32).</summary>
        internal uint LevelMask32(Renderer renderer)
        {
            uint mask = 0;
            for (int level = 0; level < m_LODs.Length && level < 32; level++)
            {
                var renderers = m_LODs[level].renderers;
                if (renderers == null) continue;
                foreach (var r in renderers)
                    if (ReferenceEquals(r, renderer))
                    {
                        mask |= 1u << level;
                        break;
                    }
            }
            return mask;
        }

        /// <summary>The levels that list a renderer, one bit per level (of the first eight).</summary>
        internal byte LevelMask(Renderer renderer) => (byte)LevelMask32(renderer);

        public LOD[] GetLODs()
        {
            var copy = new LOD[m_LODs.Length];
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i] = m_LODs[i];
                copy[i].renderers = m_LODs[i].renderers != null ? (Renderer[])m_LODs[i].renderers.Clone() : Array.Empty<Renderer>();
            }
            return copy;
        }

        [Obsolete("Use SetLODs instead.")]
        public void SetLODS(LOD[] lods) => SetLODs(lods);

        public void SetLODs(LOD[] lods)
        {
            if (lods == null) throw new ArgumentNullException(nameof(lods));
            AssignLODs(lods);
            // The group's bounds follow its new renderers (tests/projects/lodbounds counted.setlods).
            RecalculateBounds();
        }

        /// <summary>The levels, the group's bounds left as they are (a loaded or copied group keeps
        /// its own).</summary>
        void AssignLODs(LOD[] lods)
        {
            foreach (var lod in m_LODs) Attach(lod.renderers, null);
            m_LODs = new LOD[lods.Length];
            for (int i = 0; i < lods.Length; i++)
            {
                m_LODs[i] = lods[i];
                m_LODs[i].renderers = lods[i].renderers != null ? (Renderer[])lods[i].renderers.Clone() : Array.Empty<Renderer>();
            }
            for (int level = m_LODs.Length - 1; level >= 0; level--)
                Attach(m_LODs[level].renderers, this, level == 0);
            SyncNativeLod();
            ObjectDispatch.Changed(this);
        }

        void Attach(Renderer[] renderers, LODGroup group, bool first = true)
        {
            if (renderers == null) return;
            foreach (var r in renderers)
                if (r && (group != null || r.m_LODGroup == this))
                {
                    r.m_LODGroup = group;
                    r.m_FirstLOD = first;
                    // A renderer's group and levels are its own data (GPU-driven rendering reads
                    // them when the renderer is dispatched).
                    r.Dirty();
                }
        }

        public void ForceLOD(int index)
        {
            m_Forced = index;
            SyncNativeLod();
            ObjectDispatch.Changed(this);
        }

        /// <summary>
        /// The size and reference point of the levels' renderers (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/lodbounds): each renderer's local bounds carried into the group's
        /// space (its corners through the group's world-to-local matrix times the matrix its
        /// bounds are in: its local-to-world one, a static batch's at its combining) as a box,
        /// the boxes joined one after another (each union's center and extents the halves of its corners' sum and difference); the reference point the
        /// box's center, the size its largest side. Disabled renderers and those of inactive
        /// objects count, missing ones do not; without any the point is zero and the size 1.
        /// Not measured: renderers other than mesh renderers (their world bounds are boxed, with a
        /// notice).
        /// </summary>
        public void RecalculateBounds()
        {
            bool any = false;
            Vector3 center = default, extents = default;
            var toLocal = transform.worldToLocalMatrix;
            foreach (var lod in m_LODs)
                foreach (var r in lod.renderers ?? Array.Empty<Renderer>())
                {
                    if (!r) continue;
                    // A mesh renderer's local bounds through its bounds' matrix (measured), and an
                    // unrotated unit-scale billboard renderer (measured: tests/projects/speedtree7);
                    // another kind's world bounds (a skinned renderer's root bone, or a rotated /
                    // scaled billboard renderer): not measured.
                    Bounds local;
                    Matrix4x4 toGroup;
                    bool isIdentityBillboard = r.GetType() == typeof(BillboardRenderer)
                        && transform.rotation == Quaternion.identity
                        && transform.lossyScale == Vector3.one
                        && r.transform.rotation == Quaternion.identity
                        && r.transform.lossyScale == Vector3.one;
                    if (r.GetType() == typeof(MeshRenderer) || isIdentityBillboard)
                    {
                        local = r.localBounds;
                        toGroup = toLocal * r.BoundsMatrix;
                    }
                    else
                    {
                        Unbound.Runtime.Stubs.Ignored("LODGroup.RecalculateBounds of renderers other than mesh renderers",
                            "boxes their world bounds in the group's space (measured for mesh renderers only)");
                        local = r.bounds;
                        toGroup = toLocal;
                    }
                    Vector3 c = local.center, e = local.extents, min = default, max = default;
                    for (int i = 0; i < 8; i++)
                    {
                        var p = toGroup.MultiplyPoint3x4(c + new Vector3((i & 1) != 0 ? e.x : -e.x, (i & 2) != 0 ? e.y : -e.y, (i & 4) != 0 ? e.z : -e.z));
                        min = i == 0 ? p : Vector3.Min(min, p);
                        max = i == 0 ? p : Vector3.Max(max, p);
                    }
                    // The renderer's box, then its union with the boxes before it.
                    var boxCenter = (min + max) * 0.5f;
                    var boxExtents = (max - min) * 0.5f;
                    if (any)
                    {
                        min = Vector3.Min(center - extents, boxCenter - boxExtents);
                        max = Vector3.Max(center + extents, boxCenter + boxExtents);
                        boxCenter = (min + max) * 0.5f;
                        boxExtents = (max - min) * 0.5f;
                    }
                    center = boxCenter;
                    extents = boxExtents;
                    any = true;
                }
            m_LocalReferencePoint = any ? center : Vector3.zero;
            m_Size = any ? 2f * Mathf.Max(extents.x, Mathf.Max(extents.y, extents.z)) : 1f;
            SyncNativeLod();
            ObjectDispatch.Changed(this);
        }

        /// <summary>The level a camera draws (-1: none).</summary>
        internal int LevelFor(Camera camera, Vector3 cameraPosition) => LevelFor(camera, cameraPosition, worldReferencePoint, WorldSize);

        /// <summary>The level a camera draws of the group placed with a world reference point and
        /// size (a terrain's trees place their prefab's group).</summary>
        internal int LevelFor(Camera camera, Vector3 cameraPosition, Vector3 reference, float worldSize) =>
            LevelFor(CameraLodParams.For(camera, cameraPosition), reference, worldSize);

        /// <summary>
        /// The level drawn: the first from the quality settings' maximum level on whose reach the
        /// view distance is under, -1 past the last. The view distance is the reference point's
        /// distance times the view's height at distance 1 (twice the tangent of half the field of
        /// view) over the LOD bias; for an orthographic camera its height (twice the orthographic
        /// size) over the bias, at any distance. A level is drawn while this is less than the
        /// group's size over the level's height: at equality the next level is (Unity
        /// 6000.0.71f1, tests/projects/lod: the fov 90 sweep's last level ends at 5.0 exactly,
        /// the orthographic one's at size 5.0).
        /// </summary>
        int LevelFor(in CameraLodParams camera, Vector3 reference, float worldSize)
        {
            if (m_LODs.Length == 0) return -1;
            if (m_Forced >= 0) return Math.Min(m_Forced, m_LODs.Length - 1);
            float distance;
            if (camera.Orthographic)
            {
                distance = camera.DistanceOrScaleSq;
            }
            else
            {
                var to = reference - camera.CameraPosition;
                distance = Mathf.Sqrt((to.z * to.z + to.y * to.y + to.x * to.x) * camera.DistanceOrScaleSq);
            }
            for (int i = camera.MinLevel; i < m_LODs.Length; i++)
                if (distance < worldSize / m_LODs[i].screenRelativeTransitionHeight) return i;
            return -1;
        }

        /// <summary>Whether level <paramref name="level"/> (-1: none) lists the renderer.</summary>
        bool LevelDraws(int level, Renderer renderer)
        {
            if (level < 0) return false;
            var drawn = m_LODs[level].renderers;
            if (drawn == null) return false;
            for (int i = 0; i < drawn.Length; i++)
                if (ReferenceEquals(drawn[i], renderer)) return true;
            return false;
        }

        /// <summary>Whether a camera draws a renderer of the group: whether it is in the camera's level.</summary>
        internal bool Draws(Renderer renderer, Camera camera, Vector3 cameraPosition)
        {
            if (!m_Enabled || !gameObject.activeInHierarchy) return true;
            return LevelDraws(LevelFor(camera, cameraPosition), renderer);
        }

        /// <summary>Whether a camera draws a renderer: one of no LOD group, or in its group's level.</summary>
        internal static bool Drawn(Renderer renderer, Camera camera, Vector3 cameraPosition)
        {
            var group = renderer.m_LODGroup;
            if (group == null || camera == null) return true;
            if (!group) return true;
            return group.Draws(renderer, camera, cameraPosition);
        }

        /// <summary>Whether a camera with snapshotted LOD parameters draws a renderer.</summary>
        internal static bool Drawn(Renderer renderer, in CameraLodParams camera)
        {
            var group = renderer.m_LODGroup;
            if (group == null || !group) return true;
            return group.Draws(renderer, in camera, 0);
        }

        /// <summary>Fast culling path using precomputed camera LOD parameters and per-cull level caching.</summary>
        internal bool Draws(Renderer renderer, in CameraLodParams camera, int cullPass)
        {
            if (!m_Enabled || !m_GameObject.ActiveInHierarchyNoThrow) return true;
            int level;
            if (cullPass != 0 && m_CachedCullPass == cullPass)
            {
                level = m_CachedCullLevel;
            }
            else
            {
                EnsureWorldCache();
                level = LevelFor(in camera, m_WorldCacheRef, m_WorldCacheSize);
                m_CachedCullPass = cullPass;
                m_CachedCullLevel = level;
            }
            return LevelDraws(level, renderer);
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_LocalReferencePoint = body.Vector3("m_LocalReferencePoint");
            m_Size = body.Float("m_Size", 1f);
            m_FadeMode = (LODFadeMode)body.Int("m_FadeMode");
            m_AnimateCrossFading = body.Bool("m_AnimateCrossFading");
            m_LastLODIsBillboard = body.Bool("m_LastLODIsBillboard");
            m_Enabled = body.Bool("m_Enabled", true);
            var lods = new List<LOD>();
            foreach (var l in body.Get("m_LODs")?.Seq() ?? Array.Empty<YNode>())
            {
                var renderers = new List<Renderer>();
                foreach (var r in l.Get("renderers")?.Seq() ?? Array.Empty<YNode>())
                {
                    var reference = r.Ref("renderer");
                    if (!reference.IsNull && resolver.Resolve(reference, typeof(Renderer)) is Renderer renderer) renderers.Add(renderer);
                }
                lods.Add(new LOD
                {
                    screenRelativeTransitionHeight = l.Float("screenRelativeHeight"),
                    fadeTransitionWidth = l.Float("fadeTransitionWidth"),
                    renderers = renderers.ToArray(),
                });
            }
            AssignLODs(lods.ToArray());
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Vector3("m_LocalReferencePoint", m_LocalReferencePoint);
            w.Float("m_Size", m_Size);
            w.Int("m_FadeMode", (int)m_FadeMode);
            w.Bool("m_AnimateCrossFading", m_AnimateCrossFading);
            w.Bool("m_LastLODIsBillboard", m_LastLODIsBillboard);
            if (m_LODs.Length == 0) w.Line(1, "m_LODs", "[]");
            else
            {
                w.Key("m_LODs", 1);
                foreach (var lod in m_LODs)
                {
                    w.Item("screenRelativeHeight", UnityYamlWriter.Writer.Number(lod.screenRelativeTransitionHeight), 1);
                    w.Float("fadeTransitionWidth", lod.fadeTransitionWidth, 2);
                    var renderers = lod.renderers ?? Array.Empty<Renderer>();
                    if (renderers.Length == 0) w.Line(2, "renderers", "[]");
                    else
                    {
                        w.Key("renderers", 2);
                        foreach (var renderer in renderers) w.Item("renderer", w.ReferenceText(renderer), 2);
                    }
                }
            }
            w.Bool("m_Enabled", m_Enabled);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (LODGroup)source;
            m_LocalReferencePoint = s.m_LocalReferencePoint;
            m_Size = s.m_Size;
            m_FadeMode = s.m_FadeMode;
            m_AnimateCrossFading = s.m_AnimateCrossFading;
            m_LastLODIsBillboard = s.m_LastLODIsBillboard;
            m_Enabled = s.m_Enabled;
            var lods = s.GetLODs();
            for (int i = 0; i < lods.Length; i++)
            {
                var renderers = lods[i].renderers;
                for (int k = 0; k < renderers.Length; k++) renderers[k] = remap(renderers[k]) as Renderer;
            }
            AssignLODs(lods);
        }

        internal override void OnAttached()
        {
            if (m_GameObject != null) m_GameObject.m_HasRenderWorldComponent = true;
            s_Live.Add(this);
            ObjectDispatch.ComponentAdded(this);
        }

        internal override void OnEngineEnable()
        {
            SyncNativeLod();
            ObjectDispatch.Changed(this);
        }

        internal override void OnEngineDisable()
        {
            SyncNativeLod();
            ObjectDispatch.Changed(this);
        }

        internal override void OnEngineDestroy()
        {
            s_Live.Remove(this);
            foreach (var lod in m_LODs) Attach(lod.renderers, null);
            if (m_NativeLodSlot >= 0)
            {
                RenderWorldNative.DestroyLodGroup(m_NativeLodSlot);
                m_NativeLodSlot = -1;
            }
        }
    }
}
