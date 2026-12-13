using System;
using Unbound.Runtime;

namespace UnityEngine.AI
{
    /// <summary>
    /// An obstacle agents avoid in their local avoidance; a carving obstacle cuts a hole in the
    /// NavMesh (see ObstacleSystem and NavMeshCarving).
    /// </summary>
    [global::UnityEngine.@HelpURLAttribute("https://docs.unity3d.com/Packages/com.unity.ai.navigation@2.0/manual/NavMeshObstacle.html")] [ClassId(208)]
    public sealed partial class NavMeshObstacle : Behaviour
    {
        float m_Height = 1f;
        float m_Radius = 0.5f;
        Vector3 m_Velocity;
        bool m_Carving;
        bool m_CarveOnlyStationary = true;
        float m_CarvingMoveThreshold = 0.1f;
        float m_CarvingTimeToStationary = 0.5f;
        NavMeshObstacleShape m_Shape = NavMeshObstacleShape.Box;
        Vector3 m_Center;
        Vector3 m_Size = Vector3.one;

        public NavMeshObstacle() { }

        /// <summary>Its shape, centre or size was set since the last carving decision: the hole is
        /// cut again then, without counting as a move.</summary>
        internal bool m_ShapeChanged;

        /// <summary>Unity 6000.0.71f1 keeps one box of extents for both shapes (tests/projects/defaultcontrols
        /// obstacle.*): the height reads the extents' height and setting it sets the size's; the
        /// radius reads the extents' width and setting it sets the size's width and depth; changing
        /// the shape fits the obstacle again (<see cref="FitExtents"/>). Other releases keep a
        /// height and radius of their own, unmeasured.</summary>
        static bool OneBox => Compat.DefaultConstructorStateMeasured;

        /// <summary>A new box's extents and a capsule's after a shape change.</summary>
        static readonly Vector3 BoxDefaultSize = Vector3.one, CapsuleDefaultSize = new Vector3(1f, 2f, 1f);

        public float height
        {
            get => OneBox ? m_Size.y * 0.5f : m_Height;
            set
            {
                if (OneBox) m_Size.y = Mathf.Max(0f, value);
                else m_Height = Mathf.Max(0f, value);
                m_ShapeChanged = true;
            }
        }

        public float radius
        {
            get => OneBox ? m_Size.x * 0.5f : m_Radius;
            set
            {
                if (OneBox) m_Size.x = m_Size.z = 2f * Mathf.Max(0f, value);
                else m_Radius = Mathf.Max(0f, value);
                m_ShapeChanged = true;
            }
        }

        /// <summary>The capsule's radius and full height the obstacle stands with (its extents'
        /// width and height in Unity 6000.0.71f1).</summary>
        internal float ShapeRadius => OneBox ? m_Size.x * 0.5f : m_Radius;
        internal float ShapeHeight => OneBox ? m_Size.y : m_Height;
        public Vector3 velocity { get => m_Velocity; set => m_Velocity = value; }
        public bool carving { get => m_Carving; set { m_Carving = value; } }
        public bool carveOnlyStationary { get => m_CarveOnlyStationary; set => m_CarveOnlyStationary = value; }
        public float carvingMoveThreshold { get => m_CarvingMoveThreshold; set => m_CarvingMoveThreshold = Mathf.Max(0f, value); }
        public float carvingTimeToStationary { get => m_CarvingTimeToStationary; set => m_CarvingTimeToStationary = Mathf.Max(0f, value); }
        public NavMeshObstacleShape shape
        {
            get => m_Shape;
            set
            {
                if (m_Shape == value) return;
                m_Shape = value;
                if (OneBox) FitExtents();
                m_ShapeChanged = true;
            }
        }
        public Vector3 center { get => m_Center; set { m_Center = value; m_ShapeChanged = true; } }
        public Vector3 size { get => m_Size; set { m_Size = Vector3.Max(value, Vector3.zero); m_ShapeChanged = true; } }

        /// <summary>Fits the obstacle to the GameObject's mesh, as Unity does when it is added and,
        /// in Unity 6000.0.71f1, when its shape changes (tests/projects/defaultcontrols
        /// obstacle.mesh.*, obstacle.*.switch): around the mesh's bounds, a capsule as wide as the
        /// wider of their width and depth; without a mesh the shape's default size about the
        /// origin.</summary>
        internal void FitExtents()
        {
            var filter = m_GameObject.FindComponent<MeshFilter>();
            var mesh = filter != null ? filter.sharedMesh : null;
            if (OneBox)
            {
                bool capsule = m_Shape == NavMeshObstacleShape.Capsule;
                if (mesh == null)
                {
                    m_Size = capsule ? CapsuleDefaultSize : BoxDefaultSize;
                    m_Center = Vector3.zero;
                    return;
                }
                var bounds = mesh.bounds;
                float width = 2f * Mathf.Max(bounds.extents.x, bounds.extents.z);
                m_Center = bounds.center;
                m_Size = capsule ? new Vector3(width, bounds.size.y, width) : bounds.size;
                return;
            }
            if (mesh != null)
            {
                var b = mesh.bounds;
                m_Center = b.center;
                m_Size = b.size;
                m_Radius = Mathf.Max(b.extents.x, b.extents.z);
                m_Height = b.size.y;
            }
        }

        internal override void OnAttached()
        {
            base.OnAttached();
            FitExtents();
        }

        internal override void OnEngineEnable() => ObstacleSystem.Add(this);

        internal override void OnEngineDisable() => ObstacleSystem.Remove(this);

        internal override void OnEngineDestroy() => ObstacleSystem.Remove(this);

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Shape = (NavMeshObstacleShape)body.Int("m_Shape", 1);
            m_Size = body.Vector3("m_Extents", new Vector3(0.5f, 0.5f, 0.5f)) * 2f;
            m_Center = body.Vector3("m_Center");
            m_Carving = body.Bool("m_Carve");
            m_CarveOnlyStationary = body.Bool("m_CarveOnlyStationary", true);
            m_CarvingMoveThreshold = body.Float("m_MoveThreshold", 0.1f);
            m_CarvingTimeToStationary = body.Float("m_TimeToStationary", 0.5f);
            m_Radius = m_Size.x * 0.5f;
            m_Height = m_Size.y;
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (NavMeshObstacle)source;
            m_Height = s.m_Height;
            m_Radius = s.m_Radius;
            m_Carving = s.m_Carving;
            m_CarveOnlyStationary = s.m_CarveOnlyStationary;
            m_CarvingMoveThreshold = s.m_CarvingMoveThreshold;
            m_CarvingTimeToStationary = s.m_CarvingTimeToStationary;
            m_Shape = s.m_Shape;
            m_Center = s.m_Center;
            m_Size = s.m_Size;
        }
    }

    /// <summary>The legacy link component: a link between two transforms.</summary>
    [global::System.@ObsoleteAttribute("The OffMeshLink component is no longer supported and will be removed. Use NavMeshLink instead.")] [global::UnityEngine.@HelpURLAttribute("https://docs.unity3d.com/Packages/com.unity.ai.navigation@2.0/manual/OffMeshLink.html")]
    [ClassId(191)]
    public sealed partial class OffMeshLink : Behaviour
    {
        Transform m_Start;
        Transform m_End;
        float m_CostOverride = -1f;
        bool m_BiDirectional = true;
        bool m_Activated = true;
        int m_Area;
        bool m_AutoUpdatePositions;
        int m_Link;

        public OffMeshLink() { }

        [Obsolete("activated has been deprecated together with the class. Declare the object as NavMeshLink and use activated as before.")]
        public bool activated
        {
            get => m_Activated;
            set
            {
                m_Activated = value;
                if (m_Link != 0) NavMesh.SetOffMeshConnectionActive(m_Link, value);
            }
        }

        [Obsolete("occupied has been deprecated together with the class. Declare the object as NavMeshLink and use occupied as before.")]
        public bool occupied => m_Link != 0 && NavMesh.IsOffMeshConnectionOccupied(m_Link);

        [Obsolete("costOverride has been deprecated together with the class. Declare the object as NavMeshLink and use costModifier instead.")]
        public float costOverride { get => m_CostOverride; set { m_CostOverride = value; Relink(); } }

        [Obsolete("biDirectional has been deprecated together with the class. Declare the object as NavMeshLink and use bidirectional instead.")]
        public bool biDirectional { get => m_BiDirectional; set { m_BiDirectional = value; Relink(); } }

        [Obsolete("navMeshLayer has been deprecated together with the class. Declare the object as NavMeshLink and use area instead. (UnityUpgradable) -> area")]
        public int navMeshLayer { get => m_Area; set { m_Area = value; Relink(); } }

        [Obsolete("area has been deprecated together with the class. Declare the object as NavMeshLink and use area as before.")]
        public int area { get => m_Area; set { m_Area = value; Relink(); } }

        [Obsolete("autoUpdatePositions has been deprecated together with the class. Declare the object as NavMeshLink and use autoUpdate instead.")]
        public bool autoUpdatePositions { get => m_AutoUpdatePositions; set => m_AutoUpdatePositions = value; }

        [Obsolete("startTransform has been deprecated together with the class. Declare the object as NavMeshLink and use startTransform as before.")]
        public Transform startTransform { get => m_Start; set { m_Start = value; Relink(); } }

        [Obsolete("endTransform has been deprecated together with the class. Declare the object as NavMeshLink and use endTransform as before.")]
        public Transform endTransform { get => m_End; set { m_End = value; Relink(); } }

        [Obsolete("UpdatePositions() has been deprecated together with the class. Declare the object as NavMeshLink and use UpdateLink() instead.")]
        public void UpdatePositions() => Relink();

        void Relink()
        {
            if (m_Link != 0) NavMesh.RemoveLinkInternal(m_Link);
            m_Link = 0;
            if (!isActiveAndEnabled || m_Start == null || m_End == null) return;
            var data = new NavMeshLinkData
            {
                startPosition = m_Start.position,
                endPosition = m_End.position,
                bidirectional = m_BiDirectional,
                costModifier = m_CostOverride,
                width = 0f,
                area = m_Area,
            };
            m_Link = NavMesh.AddLinkInternal(data, Vector3.zero, Quaternion.identity);
            NavMesh.InternalSetLinkOwner(m_Link, GetInstanceID());
            NavMesh.SetOffMeshConnectionActive(m_Link, m_Activated);
        }

        internal override void OnEngineEnable() => Relink();

        internal override void OnEngineDisable()
        {
            if (m_Link != 0) NavMesh.RemoveLinkInternal(m_Link);
            m_Link = 0;
        }

        internal override void OnEngineDestroy() => OnEngineDisable();

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            var start = body.Ref("m_Start");
            var end = body.Ref("m_End");
            m_Start = start.IsNull ? null : resolver.Resolve(start, typeof(Transform)) as Transform;
            m_End = end.IsNull ? null : resolver.Resolve(end, typeof(Transform)) as Transform;
            m_CostOverride = body.Float("m_CostOverride", -1f);
            m_BiDirectional = body.Bool("m_BiDirectional", true);
            m_Activated = body.Bool("m_Activated", true);
            m_Area = body.Int("m_AreaIndex");
            m_AutoUpdatePositions = body.Bool("m_AutoUpdatePositions");
        }
    }
}

namespace Unbound.Runtime
{
    using System.Collections.Generic;
    using System.Runtime.CompilerServices;
    using DotRecast.Core.Numerics;
    using DotRecast.Detour;
    using DotRecast.Detour.Crowd;
    using UnityEngine;
    using UnityEngine.AI;

    /// <summary>
    /// The enabled obstacles, and their shapes in the agents' local avoidance.
    /// </summary>
    // Documented (Scripting API 6000.0, NavMeshObstacle; Manual "NavMesh Obstacle" and "Inner
    // Workings of the Navigation System", AI Navigation 2.0): an obstacle for agents to avoid; by
    // default it affects only the agents' avoidance, not their paths: agents plot paths ignoring it
    // and sidestep it as they move, and one blocking a gap stops them until it is clear. Local
    // avoidance only looks at imminent collisions: it cannot steer around traps or a blocked path.
    // A carving obstacle cuts a hole in the NavMesh, which paths route around, when it stands still
    // (carveOnlyStationary, after carvingTimeToStationary) or as it moves past carvingMoveThreshold;
    // while it moves without carving it is an obstruction for avoidance; the hole takes effect in
    // the next frame.
    //
    // C1: carving (see UpdateCarving for the timing, NavMeshCarving for the hole's shape). The hole
    // is cut into the tiles when Unbound next refreshes its NavMesh, and the agents following a path
    // plan it again as for any NavMesh change (AgentSystem.Rebuild); isPathStale is not set
    // (carving is not among its documented causes). Unbound's choice (unmeasured): an obstacle
    // whose hole is in the NavMesh is not an avoidance obstacle as well; one moving without a hole
    // (carveOnlyStationary) is.
    //
    // Avoidance: each enabled obstacle is one or more circles that the agents of every agent type
    // avoid in their crowd as they avoid other agents, moving at the obstacle's velocity. The
    // circles are fixed crowd members that never move themselves. They contribute to collision
    // prediction and contact. On the measured release only agents contribute to separation steering
    // before prediction (tests/projects/navpath, obstacle-separation).
    // C2 (Unbound's choice, unmeasured): the obstacle's position is read from its transform when the
    //   agents update.
    // C3: its velocity in avoidance is the velocity property; an obstacle a script moves without
    //   setting it is avoided where it stands. Documented support: the velocity page's own example
    //   (Scripting API 6000.0 NavMeshObstacle.velocity, ManualObstacleVelocityUpdater,
    //   https://docs.unity3d.com/6000.0/Documentation/ScriptReference/AI.NavMeshObstacle-velocity.html)
    //   is a script that moves the object and computes and sets velocity itself. Obstacles moved by
    //   physics or animation are unmeasured.
    // C4: a capsule has radius times the larger horizontal scale and shaft along its local up axis.
    //   On the measured release (navpath obstacle-separation and obstacle-shapes), capsule obstacles
    //   enter the proximity grid by their per-axis horizontal extents, rank as neighbours by the
    //   half-diagonal of those extents without a vertical pre-cull, clip their shaft against the
    //   agent's height span with the horizontal cap margin (1 - |axis.y|) * radius (using full
    //   radius when the shaft overlaps the agent's height and the clipped cap radius sqrt(r^2 - dy^2)
    //   when it lies wholly above or below, collapsing to a single inward-pushing cap circle only
    //   for |axis.y| > 0.99), and contribute endpoint circles plus a padded moving segment to
    //   velocity sampling. Other releases keep an upright circle at the center.
    // C5: on the measured release (navpath obstacle-shapes), a box obstacle enters the proximity
    //   grid and neighbour ranking by its center and rotated world half-extents without a vertical
    //   pre-cull, clips its 3D corners and edges strictly against the agent's height span (0, height)
    //   into a 2D convex hull, pushes overlapping agents out from the nearest point on the centroid-
    //   wedge edge, and adds facing or touching hull edges as padded moving segments plus their
    //   adjacent vertices as circles to velocity sampling. Other releases approximate a box with
    //   at most MaxBoxCircles (16) circles covering its horizontal rectangle, reporting once per run
    //   when a box is longer than 16 times its width.
    // C6 (Unbound's choice, unmeasured for unmeasured releases): on unmeasured releases, obstacles
    //   count for an agent whose height span overlaps their own (bottom not above head, top not
    //   below feet). On the measured release, capsules and boxes defer vertical culling to clipping.
    // C7 (Unbound's choice, unmeasured): an obstacle circle whose centre lies beyond an agent's
    //   neighbour range is not seen, and circles take places among the agent's nearest neighbours as
    //   other agents do. Limit: the crowd gathers at most DtCrowd.NeighbourCandidates (64) neighbour
    //   candidates per agent from the proximity-grid cells its range touches before it keeps the
    //   soonest reachable (DtCrowd GetNeighbours), so obstacle circles there can leave agents out. To
    //   keep that from happening needlessly, only circles that can be an agent's neighbour are fed:
    //   within the square of some walking agent's neighbour reach, with an overlapping height span
    //   (C6). When an agent's candidates still exceed that with obstacle circles among them, it is
    //   reported once per run.
    // C8: agents keep apart from obstacle circles and are pushed out of them; agents with
    //   NoObstacleAvoidance gather no neighbours, obstacle circles included, so they are not: they
    //   walk through obstacles (matches the Unity 6000.0.71f1 Editor, tests/projects/navpath
    //   `replan.none`), although the AI Navigation 2.0 Manual, NavMesh Agent component
    //   (https://docs.unity3d.com/Packages/com.unity.ai.navigation@2.0/manual/NavMeshAgent.html),
    //   Quality None, says "collisions resolve, but other agents and obstacles are not actively
    //   avoided". Documented support: Manual, NavMesh Obstacle
    //   (https://docs.unity3d.com/Packages/com.unity.ai.navigation@2.0/manual/AboutObstacles.html):
    //   "NavMesh Agents try to avoid collisions with the NavMesh Obstacle, and when close, they
    //   collide with the NavMesh Obstacle." How far and how fast a collision resolves is unmeasured.
    internal static class ObstacleSystem
    {
        static readonly List<NavMeshObstacle> s_Obstacles = new List<NavMeshObstacle>();
        /// <summary>A box was covered by fewer circles than its length needs (C5; once per run).</summary>
        internal static bool s_WarnedLongBox;
        /// <summary>An agent's neighbour candidates exceeded the crowd's cap with obstacle circles
        /// among them (C7; once per run).</summary>
        internal static bool s_WarnedCandidates;

        internal static void Add(NavMeshObstacle obstacle)
        {
            if (!s_Registered)
            {
                s_Registered = true;
                // The holes decided are cut before the agents' transform sync at the same node
                // (whichever registers first), which places the agents on the cut NavMesh: an agent
                // placed again by a cut stands there from this frame's Update (Unbound's order;
                // unmeasured). The obstacles' holes are decided after the scripts' Update
                // (PreLateUpdate's AIUpdatePostScript), so a change made in Update or a coroutine
                // is cut at the next frame (measured: tests/projects/navpath carve.rules) and one
                // made in LateUpdate the frame after (tests/projects/navmesh).
                PlayerLoopDriver.RegisterFirst(typeof(UnityEngine.PlayerLoop.PreUpdate.AIUpdate), ApplyCarving);
                PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.PreLateUpdate.AIUpdatePostScript), DecideCarving);
            }
            if (!s_Obstacles.Contains(obstacle)) s_Obstacles.Add(obstacle);
        }

        internal static void Remove(NavMeshObstacle obstacle) => s_Obstacles.Remove(obstacle);

        static bool s_Registered;

        // ------------------------------------------------------------------ carving

        /// <summary>A carving obstacle's hole: its transform when last counted as moving, whether
        /// it is moving (stationary-only carving) and how long it has stood still since, the hole
        /// in the NavMesh and the one decided for the next update.</summary>
        sealed class Carve
        {
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal Vector3 Scale;
            /// <summary>The squared length of the obstacle's extents in the world then.</summary>
            internal float ExtentSq;
            internal bool Moving;
            internal float Still;
            internal NavMeshCarving.Footprint Applied;
            internal bool Pending;
            internal NavMeshCarving.Footprint Next;
            /// <summary>The hole as it will be once the pending change is taken in.</summary>
            internal NavMeshCarving.Footprint Target => Pending ? Next : Applied;

            internal void Snapshot(NavMeshObstacle obstacle)
            {
                var t = obstacle.transform;
                Position = t.position;
                Rotation = t.rotation;
                Scale = t.lossyScale;
                ExtentSq = WorldExtents(obstacle, Scale).sqrMagnitude;
            }

            /// <summary>Moved since the snapshot by more than <paramref name="threshold"/>: its
            /// position (in 3D), its turn (the angle in radians times the length of its scale and
            /// of its extents) or its scale (the change times the length of its extents).
            /// Matches the Unity 6000.0.71f1 Editor, tests/projects/navpath carve.rules (a 5.7
            /// degree turn and an 8 % scale of a 1 m box count as moving at threshold 0.1).</summary>
            internal bool HasMoved(Transform t, float threshold)
            {
                float sq = threshold * threshold;
                if ((t.position - Position).sqrMagnitude > sq) return true;
                var rotation = t.rotation;
                if (!QuaternionMath.Equal(rotation, Rotation))
                {
                    float dot = Mathf.Min(Mathf.Abs(QuaternionMath.Dot(Rotation, rotation)), 1f);
                    float angle = Mathf.Acos(dot) * 2f;
                    if (sq < angle * angle * Scale.sqrMagnitude * ExtentSq) return true;
                }
                return sq < (t.lossyScale - Scale).sqrMagnitude * ExtentSq;
            }

            internal void Schedule(NavMeshCarving.Footprint hole)
            {
                Pending = true;
                Next = hole;
            }
        }

        static readonly Dictionary<NavMeshObstacle, Carve> s_Carves = new Dictionary<NavMeshObstacle, Carve>(ReferenceEqualityComparer.Instance);
        static readonly List<NavMeshCarving.Footprint> s_Holes = new List<NavMeshCarving.Footprint>();
        static readonly List<NavMeshObstacle> s_Gone = new List<NavMeshObstacle>();
        static readonly Comparison<NavMeshCarving.Footprint> s_HoleOrder = (a, b) =>
            a.Center.x != b.Center.x ? a.Center.x.CompareTo(b.Center.x)
            : a.Center.z != b.Center.z ? a.Center.z.CompareTo(b.Center.z)
            : a.Center.y != b.Center.y ? a.Center.y.CompareTo(b.Center.y)
            : b.ExtentSq.CompareTo(a.ExtentSq);

        /// <summary>The holes added or removed by this carving update (reused).</summary>
        static readonly List<NavMeshCarving.Footprint> s_Removed = new();
        static readonly HashSet<NavMeshCarving.Footprint> s_Added = new();

        /// <summary>The holes in the NavMesh now.</summary>
        internal static IReadOnlyList<NavMeshCarving.Footprint> Holes => s_Holes;

        static bool Carving(NavMeshObstacle obstacle) => obstacle != null && obstacle.carving && obstacle.isActiveAndEnabled;

        /// <summary>Forgets every hole at once (tests between cases).</summary>
        internal static void ResetCarving()
        {
            s_Carves.Clear();
            if (s_Holes.Count == 0) return;
            s_Holes.Clear();
            NavWorld.MarkDirty();
        }

        /// <summary>The obstacle's hole is in the NavMesh.</summary>
        internal static bool IsCarved(NavMeshObstacle obstacle) => s_Carves.TryGetValue(obstacle, out var c) && c.Applied != null;

        /// <summary>Both halves of the carving update in a row (tests): the holes decided before
        /// are cut, then each carving obstacle's hole is decided for the next cut.</summary>
        // Documented (AI Navigation 2.0 Manual, NavMesh Obstacle; Scripting API 6000.0
        // NavMeshObstacle): with carveOnlyStationary (the default) the hole is removed when the
        // obstacle moves (more than carvingMoveThreshold) and comes back once it has stood still for
        // more than carvingTimeToStationary; without it the hole moves whenever the obstacle has
        // moved more than carvingMoveThreshold; the result is available in the next frame.
        // Measured (tests/projects/navmesh, agents.f*.holes, 0.02 s frames): an obstacle added or a
        // change made in LateUpdate of frame N shows in the NavMesh from Update of frame N + 2, and
        // agents replan in that frame; a new obstacle is carved at once (no wait to be stationary);
        // a move of 0.05 m (threshold 0.1) leaves the hole; after a move of 1.25 m in frame 180 the
        // hole is gone from frame 182 and back at the new place from frame 208 (0.5 s: carved once
        // more than that has passed); turning carving off removes the hole in the same two frames.
        // "Moved" compares the obstacle's transform with where it was last counted as moving
        // (Carve.HasMoved; measured: tests/projects/navpath carve.rules); the time standing still
        // adds up the frames' Time.deltaTime.
        internal static void UpdateCarving()
        {
            ApplyCarving();
            DecideCarving();
        }

        /// <summary>The holes decided by the last carving decision are cut (PreUpdate's AIUpdate).</summary>
        internal static void ApplyCarving()
        {
            if (s_Carves.Count == 0 && s_Obstacles.Count == 0) return;
            s_Removed.Clear();
            s_Added.Clear();
            s_Gone.Clear();
            foreach (var pair in s_Carves)
            {
                var c = pair.Value;
                if (c.Pending)
                {
                    if (!ReferenceEquals(c.Applied, c.Next))
                    {
                        if (c.Applied != null) s_Removed.Add(c.Applied);
                        if (c.Next != null) s_Added.Add(c.Next);
                    }
                    c.Applied = c.Next;
                    c.Pending = false;
                }
                if (c.Applied == null && !Carving(pair.Key)) s_Gone.Add(pair.Key);
            }
            foreach (var gone in s_Gone) s_Carves.Remove(gone);
            if (s_Removed.Count != 0 || s_Added.Count != 0)
            {
                s_Holes.Clear();
                foreach (var c in s_Carves.Values)
                    if (c.Applied != null) s_Holes.Add(c.Applied);
                // Cut in order of their centres' x, then z, then y, the larger first at the same
                // place (Unity's order: holes overlapping in one polygon split it accordingly).
                s_Holes.Sort(s_HoleOrder);
                // Cut the affected tiles so agents see the changed mesh in this frame's update.
                NavWorld.HolesChanged(s_Removed, s_Added);
            }
        }

        /// <summary>Each carving obstacle's hole is decided for the next cut (PreLateUpdate's
        /// AIUpdatePostScript).</summary>
        internal static void DecideCarving()
        {
            if (s_Carves.Count == 0 && s_Obstacles.Count == 0) return;
            float dt = Time.deltaTime;
            foreach (var obstacle in s_Obstacles)
            {
                bool reshaped = obstacle.m_ShapeChanged;
                obstacle.m_ShapeChanged = false;
                if (!Carving(obstacle)) continue;
                if (!s_Carves.TryGetValue(obstacle, out var c))
                {
                    c = new Carve();
                    c.Snapshot(obstacle);
                    s_Carves[obstacle] = c;
                    c.Schedule(FootprintOf(obstacle));
                    continue;
                }
                // Reshaped: cut again as it is now (a moving stationary-only obstacle stays uncut);
                // its transform is taken as the new reference, so a move in the same frame does not
                // count (measured: tests/projects/navpath carve.rules, a stationary-only box moving
                // while its size is set every frame is cut every frame).
                if (reshaped)
                {
                    c.Snapshot(obstacle);
                    if (!obstacle.carveOnlyStationary || !c.Moving) c.Schedule(FootprintOf(obstacle));
                    continue;
                }
                var t = obstacle.transform;
                float threshold = Mathf.Max(obstacle.carvingMoveThreshold, MinMoveThreshold);
                if (obstacle.carveOnlyStationary)
                {
                    if (!c.Moving)
                    {
                        if (c.HasMoved(t, threshold))
                        {
                            c.Moving = true;
                            c.Still = 0f;
                            c.Snapshot(obstacle);
                            if (c.Target != null) c.Schedule(null);
                        }
                        else if (c.Target == null) c.Schedule(FootprintOf(obstacle));
                    }
                    // Moving: still once it has stayed within a tenth of the threshold of where it
                    // was last seen moving for more than carvingTimeToStationary.
                    else if (c.HasMoved(t, Mathf.Max(threshold * StillFraction, MinMoveThreshold)))
                    {
                        c.Still = 0f;
                        c.Snapshot(obstacle);
                    }
                    else
                    {
                        c.Still += dt;
                        if (c.Still > obstacle.carvingTimeToStationary)
                        {
                            c.Moving = false;
                            c.Schedule(FootprintOf(obstacle));
                        }
                    }
                }
                else if (c.HasMoved(t, threshold))
                {
                    c.Snapshot(obstacle);
                    c.Schedule(FootprintOf(obstacle));
                }
                else if (c.Target == null) c.Schedule(FootprintOf(obstacle));
            }
            foreach (var pair in s_Carves)
                if (!Carving(pair.Key) && pair.Value.Target != null) pair.Value.Schedule(null);
        }

        /// <summary>A capsule's hole: eight directions, at its radius over cos(pi / 8), and the cap ring
        /// at cos(pi / 4) of that.</summary>
        const int CapsuleDirections = 8;
        const float CapsuleOctagon = 1.0823922f;
        const float CapsuleCap = 0.70710677f;

        /// <summary>The smallest move threshold (moves below it never count).</summary>
        const float MinMoveThreshold = 1e-5f;

        /// <summary>While a stationary-only obstacle is moving, it stands still once it moves less
        /// than this part of its threshold.</summary>
        const float StillFraction = 0.1f;

        /// <summary>The obstacle's extents in the world for <paramref name="scale"/>: a box's half
        /// size, a capsule's radius across (the larger of x and z scale) and half its height.</summary>
        static Vector3 WorldExtents(NavMeshObstacle obstacle, Vector3 scale)
        {
            scale = new Vector3(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z));
            if (obstacle.shape == NavMeshObstacleShape.Capsule)
            {
                float r = obstacle.ShapeRadius * Mathf.Max(scale.x, scale.z);
                return new Vector3(r, obstacle.ShapeHeight * 0.5f * scale.y, r);
            }
            return Vector3.Scale(obstacle.size * 0.5f, scale);
        }

        /// <summary>The obstacle's outline on the ground and its height span, where it stands now.</summary>
        internal static NavMeshCarving.Footprint FootprintOf(NavMeshObstacle obstacle)
        {
            var t = obstacle.transform;
            var points = new List<Vector2>();
            float bottom, top;
            if (obstacle.shape == NavMeshObstacleShape.Capsule)
            {
                // Eight directions round its axis at the radius over cos 22.5 degrees (the octagon
                // round its circle), at both ends of its straight part, a ring at 45 degrees up its
                // caps and the caps' tips; the hole is their outline seen from above (matches the
                // Unity 6000.0.71f1 Editor, tests/projects/navpath carve.rules capsules).
                var center = t.TransformPoint(obstacle.center);
                var extents = WorldExtents(obstacle, t.lossyScale);
                float radius = Mathf.Max(extents.x, extents.z);
                float straight = Mathf.Max(extents.y - radius, 0f);
                // The rotation's matrix columns in float.
                var axes = Matrix4x4.Rotate(t.rotation);
                Vector3 right = axes.GetColumn(0), up = axes.GetColumn(1), forward = axes.GetColumn(2);
                float ring = radius * CapsuleOctagon;
                float cap = CapsuleCap * radius * CapsuleOctagon;
                bottom = float.MaxValue;
                top = float.MinValue;
                void Add(Vector3 p)
                {
                    points.Add(new Vector2(p.x, p.z));
                    bottom = Mathf.Min(bottom, p.y);
                    top = Mathf.Max(top, p.y);
                }
                for (int i = 0; i < CapsuleDirections; i++)
                {
                    // Summed in this order, the points round as the Editor's (ties such as the turned
                    // octagon's sides decide how the polygons round it are split; carve.rules).
                    float a = i * 2f * MathF.PI / CapsuleDirections;
                    Vector3 across = right * MathF.Cos(a), along = forward * MathF.Sin(a);
                    var atRing = along * ring + across * ring + center;
                    var atCap = along * cap + across * cap + center;
                    Add(atRing - up * straight);
                    Add(atRing + up * straight);
                    Add(atCap - up * (cap + straight));
                    Add(atCap + up * (cap + straight));
                }
                Add(center - up * (ring + straight));
                Add(center + up * (ring + straight));
            }
            else
            {
                bottom = float.MaxValue;
                top = float.MinValue;
                var half = obstacle.size * 0.5f;
                for (int i = 0; i < 8; i++)
                {
                    var corner = t.TransformPoint(obstacle.center + new Vector3((i & 1) != 0 ? half.x : -half.x,
                        (i & 2) != 0 ? half.y : -half.y, (i & 4) != 0 ? half.z : -half.z));
                    points.Add(new Vector2(corner.x, corner.z));
                    bottom = Mathf.Min(bottom, corner.y);
                    top = Mathf.Max(top, corner.y);
                }
            }
            return new NavMeshCarving.Footprint
            {
                Outline = points.ToArray(), Bottom = bottom, Top = top,
                Center = t.TransformPoint(obstacle.center), ExtentSq = WorldExtents(obstacle, t.lossyScale).sqrMagnitude,
            };
        }

        // ------------------------------------------------------------------ avoidance

        /// <summary>The most circles a box becomes (C5).</summary>
        internal const int MaxBoxCircles = 16;

        /// <summary>The most neighbour candidates the crowd gathers for an agent before it keeps the
        /// soonest reachable (DtCrowd.GetNeighbours; C7).</summary>
        internal const int NeighbourCandidates = DtCrowd.NeighbourCandidates;

        readonly struct Circle
        {
            internal readonly Vector3 Center;
            internal readonly float Radius;
            internal readonly float Bottom;
            internal readonly float Height;
            internal readonly Vector3 Velocity;
            internal readonly NavMeshObstacle Owner;
            internal readonly bool IsCapsule;
            /// <summary>Unit up axis of a measured capsule obstacle, oriented with y >= 0.</summary>
            internal readonly Vector3 CapsuleAxis;
            /// <summary>Half the distance between the cap sphere centers of a measured capsule obstacle.</summary>
            internal readonly float CapsuleHalfShaft;
            internal readonly bool IsBox;
            internal readonly Vector3 BoxHalfExtents;
            internal readonly Vector3 BoxAxisX;
            internal readonly Vector3 BoxAxisY;
            internal readonly Vector3 BoxAxisZ;
            internal bool UsesShapeCenter => IsCapsule || IsBox;
            /// <summary>Horizontal world extents along X and Z from the obstacle center.</summary>
            internal float ExtentX => IsCapsule
                ? Radius + Mathf.Abs(CapsuleAxis.x) * CapsuleHalfShaft
                : IsBox
                    ? Mathf.Abs(BoxAxisX.x) * BoxHalfExtents.x + Mathf.Abs(BoxAxisY.x) * BoxHalfExtents.y + Mathf.Abs(BoxAxisZ.x) * BoxHalfExtents.z
                    : Radius;
            internal float ExtentZ => IsCapsule
                ? Radius + Mathf.Abs(CapsuleAxis.z) * CapsuleHalfShaft
                : IsBox
                    ? Mathf.Abs(BoxAxisX.z) * BoxHalfExtents.x + Mathf.Abs(BoxAxisY.z) * BoxHalfExtents.y + Mathf.Abs(BoxAxisZ.z) * BoxHalfExtents.z
                    : Radius;

            internal void ExtentsIn(DtSurface frame, out float ex, out float ez)
            {
                if (frame == null || !frame.rotated)
                {
                    ex = ExtentX;
                    ez = ExtentZ;
                    return;
                }
                if (IsCapsule)
                {
                    var axis = frame.ToLocalDirection(NavMesh.V(CapsuleAxis));
                    ex = Radius + MathF.Abs(axis.X) * CapsuleHalfShaft;
                    ez = Radius + MathF.Abs(axis.Z) * CapsuleHalfShaft;
                    return;
                }
                if (IsBox)
                {
                    var ax = frame.ToLocalDirection(NavMesh.V(BoxAxisX));
                    var ay = frame.ToLocalDirection(NavMesh.V(BoxAxisY));
                    var az = frame.ToLocalDirection(NavMesh.V(BoxAxisZ));
                    ex = MathF.Abs(ax.X) * BoxHalfExtents.x + MathF.Abs(ay.X) * BoxHalfExtents.y + MathF.Abs(az.X) * BoxHalfExtents.z;
                    ez = MathF.Abs(ax.Z) * BoxHalfExtents.x + MathF.Abs(ay.Z) * BoxHalfExtents.y + MathF.Abs(az.Z) * BoxHalfExtents.z;
                    return;
                }
                ex = ez = Radius;
            }

            internal Circle(Vector3 center, float radius, float bottom, float top, Vector3 velocity,
                NavMeshObstacle owner, bool isCapsule = false, Vector3 capsuleAxis = default, float capsuleHalfShaft = 0f,
                bool isBox = false, Vector3 boxHalfExtents = default,
                Vector3 boxAxisX = default, Vector3 boxAxisY = default, Vector3 boxAxisZ = default)
            {
                Center = center;
                Radius = radius;
                Bottom = bottom;
                Height = Mathf.Max(0f, top - bottom);
                Velocity = velocity;
                Owner = owner;
                IsCapsule = isCapsule;
                CapsuleAxis = capsuleAxis;
                CapsuleHalfShaft = capsuleHalfShaft;
                IsBox = isBox;
                BoxHalfExtents = boxHalfExtents;
                BoxAxisX = boxAxisX;
                BoxAxisY = boxAxisY;
                BoxAxisZ = boxAxisZ;
            }
        }

        /// <summary>The obstacle circles in each crowd, reused from update to update.</summary>
        static readonly ConditionalWeakTable<DtCrowd, List<DtCrowdAgent>> s_InCrowd = new ConditionalWeakTable<DtCrowd, List<DtCrowdAgent>>();
        static readonly List<Circle> s_Circles = new List<Circle>();
        /// <summary>The circles fed this update (near a walking agent) and their crowd positions.</summary>
        static readonly List<Circle> s_Near = new List<Circle>();
        static readonly List<RcVec3f> s_NearPositions = new List<RcVec3f>();

        /// <summary>Prepare the obstacle circles once for both grid sizing and crowd insertion.
        /// Each participant contributes its diameter and predicted travel, so a large or fast
        /// obstacle does not span an arbitrarily large number of cells.</summary>
        internal static void AddToGridCellSums(float horizon, ref float sx, ref float sz, ref int count)
        {
            CollectCircles();
            foreach (var circle in s_Circles)
            {
                DtCrowd.AddToGridCell(circle.ExtentX, circle.ExtentZ, NavMesh.V(circle.Velocity), horizon, ref sx, ref sz);
                count++;
            }
        }

        static void CollectCircles()
        {
            s_Circles.Clear();
            bool measuredShapes = Compat.NavMeshObstacleShapesMeasured;
            foreach (var obstacle in s_Obstacles)
                if (obstacle != null && obstacle.isActiveAndEnabled && !IsCarved(obstacle))
                    AddCircles(obstacle, s_Circles, measuredShapes);
        }

        /// <summary>Before <paramref name="crowd"/> updates: the enabled obstacles,
        /// where they are now, become its obstacle circles, those near a walking agent (C7). Without
        /// obstacles (and none fed before) the crowd is left untouched.</summary>
        internal static void Feed(DtCrowd crowd)
        {
            if (!s_InCrowd.TryGetValue(crowd, out var members))
            {
                if (s_Obstacles.Count == 0) return;
                members = new List<DtCrowdAgent>();
                s_InCrowd.Add(crowd, members);
            }
            if (!crowd.Config().predictNeighbourBounds) CollectCircles();
            // Measured capsules and boxes keep their center for admission and clipping. The older
            // proxies stand on the obstacle's bottom (C6).
            var agents = crowd.GetActiveAgents();
            bool prediction = crowd.Config().predictNeighbourBounds;
            crowd.GetGridCellSize(out float cellX, out float cellZ);
            float cell = prediction ? 0f : LargestGridCell(agents, s_Circles);
            s_Near.Clear();
            s_NearPositions.Clear();
            foreach (var c in s_Circles)
            {
                var position = new RcVec3f(c.Center.x, c.UsesShapeCenter ? c.Center.y : c.Bottom, c.Center.z);
                if (!NearAWalkingAgent(crowd, agents, position, c, cell, prediction, 1f / cellX, 1f / cellZ)) continue;
                s_Near.Add(c);
                s_NearPositions.Add(position);
            }
            while (members.Count > s_Near.Count)
            {
                crowd.RemoveAgent(members[members.Count - 1]);
                members.RemoveAt(members.Count - 1);
            }
            if (s_Near.Count == 0) return;
            if (!s_WarnedCandidates) CheckCandidates(crowd, agents, members.Count);
            bool excludeFromSeparation = Compat.NavMeshObstacleSeparationMeasured;
            for (int i = 0; i < s_Near.Count; i++)
            {
                var c = s_Near[i];
                var position = s_NearPositions[i];
                var options = new DtCrowdAgentParams
                {
                    radius = c.Radius,
                    height = c.Height,
                    maxAcceleration = 0f,
                    maxSpeed = 0f,
                    separationWeight = 0f,
                    excludeFromSeparation = excludeFromSeparation,
                    capsuleObstacle = c.IsCapsule,
                    capsuleAxis = c.IsCapsule ? NavMesh.V(c.CapsuleAxis) : RcVec3f.Zero,
                    capsuleHalfShaft = c.CapsuleHalfShaft,
                    boxObstacle = c.IsBox,
                    boxHalfExtents = c.IsBox ? NavMesh.V(c.BoxHalfExtents) : RcVec3f.Zero,
                    boxAxisX = c.IsBox ? NavMesh.V(c.BoxAxisX) : RcVec3f.Zero,
                    boxAxisY = c.IsBox ? NavMesh.V(c.BoxAxisY) : RcVec3f.Zero,
                    boxAxisZ = c.IsBox ? NavMesh.V(c.BoxAxisZ) : RcVec3f.Zero,
                    updateFlags = 0,
                    obstacleAvoidanceType = 0,
                    queryFilterType = 0,
                    userData = c.Owner,
                    // More important than any agent: every agent avoids it, and it never gives way.
                    avoidancePriority = int.MinValue,
                };
                if (i == members.Count) members.Add(crowd.AddAgent(position, options));
                var member = members[i];
                crowd.UpdateAgentParameters(member, options);
                // Not walking: the crowd neither steers, moves nor pushes it; agents still see it as
                // a neighbour.
                member.state = DtCrowdAgentState.DT_CROWDAGENT_STATE_INVALID;
                member.targetState = DtMoveRequestState.DT_CROWDAGENT_TARGET_NONE;
                member.npos = position;
                var velocity = NavMesh.V(c.Velocity);
                member.vel = velocity;
                member.dvel = velocity;
                member.nvel = velocity;
                member.pvel = velocity;
            }
        }

        /// <summary>Whether the circle, placed at <paramref name="position"/>, can be the neighbour of
        /// a walking agent of the crowd: its extent meets the square of the agent's neighbour reach
        /// in the grid selected for this update, with the crowd's height test passing (C6, C7).
        /// The legacy profile keeps its conservative radius-plus-cell test.</summary>
        static bool NearAWalkingAgent(DtCrowd crowd, IList<DtCrowdAgent> agents, RcVec3f position, Circle circle, float cell,
            bool prediction, float invX, float invZ)
        {
            float height = circle.Height;
            float horizon = NavMesh.avoidancePredictionTime;
            for (int i = 0; i < agents.Count; i++)
            {
                var ag = agents[i];
                // Obstacle circles are never walking; agents on links or off the NavMesh do not look
                // for neighbours.
                if (ag.state != DtCrowdAgentState.DT_CROWDAGENT_STATE_WALKING) continue;
                var frame = crowd.RotatedSurfaceOf(ag);
                if (!circle.UsesShapeCenter && !DtCrowd.HeightsOverlap(ag, position, height, frame)) continue;
                float reach = DtCrowd.NeighbourReach(ag, horizon);
                if (frame != null && frame.tilted)
                {
                    var agLocal = frame.ToLocal(ag.npos);
                    var obsLocal = frame.ToLocal(position);
                    var velLocal = frame.ToLocalDirection(NavMesh.V(circle.Velocity));
                    circle.ExtentsIn(frame, out float ex, out float ez);
                    float pad = MathF.Max(cell, DtCrowd.MinGridCell);
                    float reachX = reach + ex + MathF.Abs(velLocal.X) * horizon + pad;
                    float reachZ = reach + ez + MathF.Abs(velLocal.Z) * horizon + pad;
                    if (MathF.Abs(agLocal.X - obsLocal.X) <= reachX && MathF.Abs(agLocal.Z - obsLocal.Z) <= reachZ) return true;
                    continue;
                }
                if (prediction)
                {
                    int x0 = Cell(ag.npos.X - reach, invX), x1 = Cell(ag.npos.X + reach, invX);
                    int z0 = Cell(ag.npos.Z - reach, invZ), z1 = Cell(ag.npos.Z + reach, invZ);
                    if (InCells(position, NavMesh.V(circle.Velocity), circle.ExtentX, circle.ExtentZ, horizon, true,
                        x0, x1, z0, z1, invX, invZ)) return true;
                }
                else
                {
                    float reachX = reach + circle.ExtentX + cell;
                    float reachZ = reach + circle.ExtentZ + cell;
                    if (MathF.Abs(ag.npos.X - position.X) <= reachX && MathF.Abs(ag.npos.Z - position.Z) <= reachZ) return true;
                }
            }
            return false;
        }

        /// <summary>The widest grid cell the crowd can size this update (it takes the mean of what
        /// these give, see DtCrowd.BuildProximityGrid).</summary>
        static float LargestGridCell(IList<DtCrowdAgent> agents, List<Circle> circles)
        {
            float horizon = NavMesh.avoidancePredictionTime, cell = DtCrowd.MinGridCell;
            for (int i = 0; i < agents.Count; i++)
            {
                var ag = agents[i];
                cell = MathF.Max(cell, 2f * ag.option.radius + horizon * MathF.Max(MathF.Abs(ag.vel.X), MathF.Abs(ag.vel.Z)));
            }
            foreach (var c in circles)
            {
                cell = MathF.Max(cell, 2f * c.ExtentX + horizon * Mathf.Abs(c.Velocity.x));
                cell = MathF.Max(cell, 2f * c.ExtentZ + horizon * Mathf.Abs(c.Velocity.z));
            }
            return cell;
        }

        /// <summary>Reports once when a walking agent's neighbour query will gather more candidates
        /// than the crowd keeps, obstacle circles among them: the proximity-grid items (agents and
        /// the circles fed now) in the grid cells its range touches, as the crowd counts them (C7).
        /// Positions are those before the crowd updates.</summary>
        static void CheckCandidates(DtCrowd crowd, IList<DtCrowdAgent> agents, int fedBefore)
        {
            if (agents.Count - fedBefore + s_Near.Count <= NeighbourCandidates) return;
            // The cells the crowd last sized; include the same predicted bounds as its grid.
            bool prediction = crowd.Config().predictNeighbourBounds;
            float horizon = NavMesh.avoidancePredictionTime;
            crowd.GetGridCellSize(out float cellX, out float cellZ);
            float invX = 1.0f / (prediction ? cellX : crowd.GetGrid().GetCellSizeX());
            float invZ = 1.0f / (prediction ? cellZ : crowd.GetGrid().GetCellSizeY());
            for (int i = 0; i < agents.Count; i++)
            {
                var ag = agents[i];
                if (ag.state != DtCrowdAgentState.DT_CROWDAGENT_STATE_WALKING) continue;
                float range = DtCrowd.NeighbourReach(ag, NavMesh.avoidancePredictionTime);
                int x0 = Cell(ag.npos.X - range, invX), x1 = Cell(ag.npos.X + range, invX);
                int z0 = Cell(ag.npos.Z - range, invZ), z1 = Cell(ag.npos.Z + range, invZ);
                int candidates = 0, circles = 0;
                for (int j = 0; j < agents.Count; j++)
                {
                    var other = agents[j];
                    // Last update's circles are replaced by this update's below.
                    if (other.option.userData is NavMeshObstacle) continue;
                    var velocity = prediction && other.state == DtCrowdAgentState.DT_CROWDAGENT_STATE_WALKING
                        ? other.NextVelocity(Time.deltaTime) : other.vel;
                    if (InCells(other.npos, velocity, other.option.radius, other.option.radius, horizon, prediction,
                        x0, x1, z0, z1, invX, invZ)) candidates++;
                }
                for (int j = 0; j < s_Near.Count; j++)
                    if (InCells(s_NearPositions[j], NavMesh.V(s_Near[j].Velocity), s_Near[j].ExtentX, s_Near[j].ExtentZ, horizon, prediction,
                        x0, x1, z0, z1, invX, invZ)) circles++;
                if (circles == 0 || candidates + circles <= NeighbourCandidates) continue;
                s_WarnedCandidates = true;
                Debug.LogWarning("Unbound: " + (candidates + circles) + " NavMesh agents and NavMeshObstacle circles ("
                    + circles + " circles) are near one agent, more than the " + NeighbourCandidates
                    + " neighbours its avoidance considers; some may be left out of its avoidance and collisions.",
                    ag.option.userData as UnityEngine.Object);
                return;
            }
        }

        /// <summary>The proximity grid's cell of a coordinate, as the crowd's grid computes it.</summary>
        static int Cell(float v, float inv) => (int)MathF.Floor(v * inv);

        static bool InCells(RcVec3f position, RcVec3f velocity, float extentX, float extentZ, float horizon, bool prediction,
            int x0, int x1, int z0, int z1, float invX, float invZ)
        {
            var min = position;
            var max = position;
            if (prediction) DtCrowd.PredictionBounds(position, velocity, extentX, extentZ, horizon, out min, out max);
            return Cell(max.X, invX) >= x0 && Cell(min.X, invX) <= x1
                && Cell(max.Z, invZ) >= z0 && Cell(min.Z, invZ) <= z1;
        }

        /// <summary>The obstacle's shape as avoidance entries, with its height span.</summary>
        static void AddCircles(NavMeshObstacle obstacle, List<Circle> into, bool measuredShapes)
        {
            var t = obstacle.transform;
            var center = t.TransformPoint(obstacle.center);
            var scale = t.lossyScale;
            var velocity = obstacle.velocity;
            if (obstacle.shape == NavMeshObstacleShape.Capsule)
            {
                float radius = obstacle.ShapeRadius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z));
                float half = obstacle.ShapeHeight * Mathf.Abs(scale.y) * 0.5f;
                if (measuredShapes)
                {
                    Vector3 axis = t.rotation * Vector3.up;
                    float lenSq = axis.sqrMagnitude;
                    axis = lenSq > 1e-12f ? axis / Mathf.Sqrt(lenSq) : Vector3.up;
                    if (axis.y < 0f) axis = -axis;
                    float halfShaft = Mathf.Max(0f, half - radius);
                    float reachY = axis.y * halfShaft + radius;
                    into.Add(new Circle(center, radius, center.y - reachY, center.y + reachY, velocity,
                        obstacle, isCapsule: true, capsuleAxis: axis, capsuleHalfShaft: halfShaft));
                    return;
                }
                into.Add(new Circle(center, radius, center.y - half, center.y + half, velocity, obstacle));
                return;
            }
            var rotation = t.rotation;
            if (measuredShapes)
            {
                var halfExtents = WorldExtents(obstacle, scale);
                var axes = Matrix4x4.Rotate(rotation);
                Vector3 ux = axes.GetColumn(0), uy = axes.GetColumn(1), uz = axes.GetColumn(2);
                float halfH = Mathf.Abs(ux.y) * halfExtents.x + Mathf.Abs(uy.y) * halfExtents.y + Mathf.Abs(uz.y) * halfExtents.z;
                into.Add(new Circle(center, 0f, center.y - halfH, center.y + halfH, velocity,
                    obstacle, isBox: true, boxHalfExtents: halfExtents, boxAxisX: ux, boxAxisY: uy, boxAxisZ: uz));
                return;
            }
            var size = obstacle.size;
            var ax = rotation * new Vector3(size.x * scale.x * 0.5f, 0f, 0f);
            var ay = rotation * new Vector3(0f, size.y * scale.y * 0.5f, 0f);
            var az = rotation * new Vector3(0f, 0f, size.z * scale.z * 0.5f);
            float halfHeight = Mathf.Abs(ax.y) + Mathf.Abs(ay.y) + Mathf.Abs(az.y);
            // The rectangle's axes: the box's x axis turned about the vertical (its z axis turned a
            // quarter when x stands upright).
            var right = rotation * Vector3.right;
            var u = new Vector2(right.x, right.z);
            if (u.sqrMagnitude < 1e-8f)
            {
                var forward = rotation * Vector3.forward;
                u = new Vector2(forward.z, -forward.x);
            }
            u.Normalize();
            var v = new Vector2(-u.y, u.x);
            float hu = Extent(ax, u) + Extent(ay, u) + Extent(az, u);
            float hv = Extent(ax, v) + Extent(ay, v) + Extent(az, v);
            var along = hu >= hv ? u : v;
            // Half the long and short sides.
            float length = Mathf.Max(hu, hv), width = Mathf.Min(hu, hv);
            // Pieces no longer than wide, so each circle's radius is at most sqrt(2) half-widths
            // (C5); beyond MaxBoxCircles the pieces lengthen.
            bool beyondCap;
            int count;
            if (width > 0f)
            {
                float pieces = length / width - 1e-4f;
                beyondCap = pieces > MaxBoxCircles;
                count = beyondCap ? MaxBoxCircles : Mathf.Max(1, Mathf.CeilToInt(pieces));
            }
            else
            {
                beyondCap = length > 0f;
                count = beyondCap ? MaxBoxCircles : 1;
            }
            if (beyondCap && !s_WarnedLongBox)
            {
                s_WarnedLongBox = true;
                Debug.LogWarning("Unbound: NavMeshObstacle '" + obstacle.name + "' is a box more than " + MaxBoxCircles
                    + " times as long as it is wide; agents avoid it as " + MaxBoxCircles
                    + " circles that reach beyond its long sides further the longer it is.", obstacle);
            }
            float piece = length / count;
            float circleRadius = Mathf.Sqrt(width * width + piece * piece);
            for (int i = 0; i < count; i++)
            {
                float offset = -length + piece * (2 * i + 1);
                var c = center + new Vector3(along.x, 0f, along.y) * offset;
                into.Add(new Circle(c, circleRadius, center.y - halfHeight, center.y + halfHeight, velocity, obstacle));
            }
        }

        static float Extent(Vector3 axis, Vector2 direction) => Mathf.Abs(axis.x * direction.x + axis.z * direction.y);
    }
}
