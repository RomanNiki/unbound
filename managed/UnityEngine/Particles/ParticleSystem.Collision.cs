using System.Collections.Generic;
using Unbound.Runtime;
using R = Unbound.Runtime.ParticleRandom;

namespace UnityEngine
{
    // Collisions and force fields, as measured in the Editor: a particle is a sphere of half its size
    // (times the radius scale) that meets a plane or collider at a contact point, from where the
    // rest of its step's movement and its velocity are reflected (bounce on the normal part) and
    // reduced by the dampen; it loses lifetimeLoss of its start lifetime. Force fields push with
    // their direction and pull to their center with 30 × gravity.
    public sealed partial class ParticleSystem
    {
        /// <summary>The collisions of the frame so far, for OnParticleCollision and GetCollisionEvents.</summary>
        internal readonly List<(GameObject other, ParticleCollisionEvent e)> m_CollisionEvents = new List<(GameObject, ParticleCollisionEvent)>();

        static readonly HashSet<string> s_Unsupported = new HashSet<string>();

        /// <summary>The object a world collision with <paramref name="hit"/> reports to: a collider
        /// attached to a Rigidbody (a Rigidbody2D) reports to the body's GameObject, which
        /// GetCollisionEvents then takes (6000.0.71f1, tests/projects/particlecollision
        /// collide/Parent, tests/projects/particlerender collide/world2d/kinematic); the event's
        /// collider stays the one hit. A collider destroyed since a cached plane found it reports to
        /// nothing.</summary>
        internal static GameObject CollisionReceiver(Component hit)
        {
            if (hit == null) return null;
            return hit switch
            {
                Collider c => c.attachedRigidbody != null ? c.attachedRigidbody.gameObject : c.gameObject,
                Collider2D c => c.attachedRigidbody != null ? c.attachedRigidbody.gameObject : c.gameObject,
                _ => null,
            };
        }

        /// <summary>Reports a module setting Unbound does not simulate, once per setting.</summary>
        internal static void ReportUnsupported(string what)
        {
            if (s_Unsupported.Add(what)) Debug.LogWarning("Unbound: particle " + what + " is not simulated yet");
        }

        /// <summary>World collisions sweep a sphere this fraction of the particle's radius smaller,
        /// that much further than the step's movement, and place the contact that much before where
        /// the smaller sphere touches: head-on, the full sphere's contact; at a slant, slightly
        /// deeper (6000.0.71f1, tests/projects/particlerender collide/world/*).</summary>
        const float WorldSweepShrink = 0.151f;
        /// <summary>The smallest radius a world collision sweeps with.</summary>
        const float MinSweepRadius = 1e-6f;
        /// <summary>A particle whose step is shorter than this (seconds) collides with nothing: a
        /// newborn emitted where its step ends (6000.0.71f1, tests/projects/particles
        /// collision_planes_kill).</summary>
        const float MinCollisionStep = 1e-6f;
        /// <summary>A world sweep shorter than this (in world units) has no direction and hits
        /// nothing.</summary>
        const float MinSweepLength = 1e-6f;
        /// <summary>A plane is not hit by a particle whose direction of travel makes a cosine below
        /// this with its normal (moving along it).</summary>
        const float PlaneParallelCosine = 1e-4f;
        /// <summary>A speed modifier closer to zero than this leaves a bounced particle at rest.</summary>
        const float MinSpeedModifier = 1e-6f;

        /// <summary>The collision planes of the step in simulation space: normal (xyz) and offset
        /// (w), for <see cref="m_CollisionPlaneCount"/> planes in the module's order.</summary>
        Vector4[] m_CollisionPlanes = System.Array.Empty<Vector4>();
        readonly List<GameObject> m_CollisionPlaneObjects = new List<GameObject>();
        int m_CollisionPlaneCount;

        /// <summary>Puts the module's planes into simulation space for a step: each plane's up,
        /// carried in like a direction and normalized, through its point nearest the world's
        /// origin, carried in like a point. Under a non-uniform scale that is not the carried
        /// plane (6000.0.71f1, tests/projects/particlerender collide/planes/scaled_y: the planes
        /// lie where this rule puts them).</summary>
        void PrepareCollisionPlanes(in Matrix4x4 toSim, bool worldSpace)
        {
            m_CollisionPlaneCount = 0;
            m_CollisionPlaneObjects.Clear();
            var planes = m_Collision.planes;
            if (m_CollisionPlanes.Length < planes.Count) m_CollisionPlanes = new Vector4[planes.Count];
            foreach (var plane in planes)
            {
                if (plane == null) continue;
                var n = plane.up;
                float d = -Vector3.Dot(n, plane.position);
                if (!worldSpace)
                {
                    var nearest = toSim.MultiplyPoint3x4(n * -d);
                    n = toSim.MultiplyVector(n).normalized;
                    d = -Vector3.Dot(n, nearest);
                }
                m_CollisionPlanes[m_CollisionPlaneCount++] = new Vector4(n.x, n.y, n.z, d);
                m_CollisionPlaneObjects.Add(plane.gameObject);
            }
        }

        /// <summary>A collision found in a step, answered once the step's collision pass knows its
        /// number of hits (see <see cref="FlushCollisions"/>).</summary>
        struct PendingCollision
        {
            internal int slot;
            internal Vector3 contact, normal, velocity, end, before, eventSize;
            /// <summary>A cache lookup's particle size as the collision sees it (its collider force).</summary>
            internal Vector3 lookupSize;
            internal GameObject other;
            internal int colliderId;
            internal float dt, speedModifier, ageBefore;
            internal bool existing, birthSubs, birthsInFinalStep;
            /// <summary>A cache lookup waiting for the end of the pass (see DefersCacheLookup),
            /// a 2D World collision entry resolved as one pass-wide batch (see ResolveBatch2D),
            /// and whether the particle then met nothing.</summary>
            internal bool lookup, query2D, missed;
        }

        PendingCollision[] m_PendingCollisions = new PendingCollision[8];
        int m_PendingCollisionCount, m_CollisionHits;
        bool m_HasPending2D;
        float[] m_CollisionDraws = new float[12];
        /// <summary>The slot of the particle being integrated within a collision pass, or -1 when
        /// its collision is answered at once (a pass of its own).</summary>
        int m_IntegrateSlot = -1;
        /// <summary>The collision module's random lanes, seeded like the force lanes.</summary>
        readonly Random.State[] m_CollisionRandom = new Random.State[4];

        /// <summary>Whether a collision curve takes a random value (its draws decide the response).</summary>
        bool CollisionDrawsRandom
        {
            get
            {
                var C = m_Collision;
                return C.bounce.IsRandom || C.dampen.IsRandom || C.lifetimeLoss.IsRandom;
            }
        }

        /// <summary>Finds where a particle that has just moved by <paramref name="dt"/> with
        /// <paramref name="velocity"/> (simulation space, the speed modifier applied) meets a plane or
        /// collider; false when it meets none. <paramref name="size"/> is the particle's size as
        /// the collision sees it: at the end of its previous step, or of this one for a newborn
        /// (6000.0.71f1, tests/projects/particlerender inherit/collision/*, collide/*).</summary>
        bool DetectCollision(ref Particle p, Vector3 size, Vector3 velocity, float dt, in StepContext c, out PendingCollision h)
        {
            var C = m_Collision;
            h = default;
            if (dt < MinCollisionStep) return false;
            float radius = CollisionRadius(size);
            var end = p.m_Position;
            Vector3 contact, normal;
            GameObject other;
            int colliderId = 0;
            if (C.type == ParticleSystemCollisionType.Planes)
            {
                if (!PlaneContact(end, velocity, radius, out contact, out normal, out other)) return false;
                // A plane's events name its Transform as the collider (6000.0.71f1,
                // tests/projects/particlecollision collide/Plane).
                colliderId = other != null ? other.transform.GetInstanceID() : 0;
            }
            else
            {
                Component hit;
                bool found;
                if (UsesCollisionCache) found = CachedWorldContact(end, velocity, radius, dt, c, out contact, out normal, out hit);
                else if (C.mode == ParticleSystemCollisionMode.Collision2D)
                {
                    found = WorldContact2D(end, velocity, radius, dt, c, out contact, out normal, out var hit2D);
                    hit = hit2D;
                }
                else
                {
                    found = WorldContact(end, velocity, radius, dt, c, out contact, out normal, out var hit3D);
                    hit = hit3D;
                }
                if (!found) return false;
                other = CollisionReceiver(hit);
                colliderId = hit != null ? hit.GetInstanceID() : 0;
                // A 2D query pushes the bodies it hits itself (see Query2D).
                if (C.colliderForce != 0f && hit != null && hit is Collider collider3D)
                    ApplyColliderForce(collider3D.attachedRigidbody, contact, normal, velocity, radius, c);
            }

            h.contact = contact;
            h.normal = normal;
            h.other = other;
            h.colliderId = colliderId;
            h.velocity = velocity;
            h.end = end;
            h.dt = dt;
            return true;
        }

        /// <summary>Collides a particle (see <see cref="DetectCollision"/>): true when it meets
        /// nothing or survives the hit. Inside a collision pass whose curves take random values the
        /// hit is queued (<paramref name="deferred"/>) and answered by <see cref="FlushCollisions"/>;
        /// otherwise it is answered now.</summary>
        bool Collide(ref Particle p, Vector3 size, Vector3 velocity, float dt, float speedModifier, in StepContext c, out bool deferred)
        {
            deferred = false;
            bool inPass = m_IntegrateSlot >= 0 && System.Runtime.CompilerServices.Unsafe.AreSame(ref p, ref m_Particles[m_IntegrateSlot])
                && (m_PendingCollisionCount == 0 || m_PendingCollisions[m_PendingCollisionCount - 1].slot != m_IntegrateSlot);
            var C = m_Collision;
            if (inPass && dt >= MinCollisionStep && Compat.ParticleCollision2DSystemShapesMeasured
                && C.type == ParticleSystemCollisionType.World && C.mode == ParticleSystemCollisionMode.Collision2D)
            {
                if (m_PendingCollisionCount == m_PendingCollisions.Length) System.Array.Resize(ref m_PendingCollisions, m_PendingCollisionCount * 2);
                m_PendingCollisions[m_PendingCollisionCount++] = new PendingCollision
                {
                    slot = m_IntegrateSlot, query2D = true, velocity = velocity, end = p.m_Position, dt = dt, speedModifier = speedModifier,
                    lookupSize = size,
                };
                m_HasPending2D = true;
                deferred = true;
                return true;
            }
            if (inPass && dt >= MinCollisionStep && DefersCacheLookup(m_IntegrateSlot))
            {
                if (m_PendingCollisionCount == m_PendingCollisions.Length) System.Array.Resize(ref m_PendingCollisions, m_PendingCollisionCount * 2);
                m_PendingCollisions[m_PendingCollisionCount++] = new PendingCollision
                {
                    slot = m_IntegrateSlot, lookup = true, velocity = velocity, end = p.m_Position, dt = dt, speedModifier = speedModifier,
                    lookupSize = size,
                };
                deferred = true;
                return true;
            }
            if (!DetectCollision(ref p, size, velocity, dt, c, out var h)) return true;
            h.speedModifier = speedModifier;
            // Inside a pass only the particle of the slot being integrated queues its hit; one
            // emitted meanwhile (a sub-emitter cycle back to this system, also into that slot of a
            // full ring buffer) answers it at once.
            if (inPass)
            {
                m_CollisionHits++;
                if (!CollisionDrawsRandom)
                    return RespondToCollision(ref p, h, c, CurveAtStart(C.bounce, 0f), CurveAtStart(C.dampen, 0f), CurveAtStart(C.lifetimeLoss, 0f));
                h.slot = m_IntegrateSlot;
                if (m_PendingCollisionCount == m_PendingCollisions.Length) System.Array.Resize(ref m_PendingCollisions, m_PendingCollisionCount * 2);
                m_PendingCollisions[m_PendingCollisionCount++] = h;
                deferred = true;
                return true;
            }
            // A hit outside a pass is a pass of its own.
            DrawCollisionValues(1);
            return RespondToCollision(ref p, h, c, CurveAtStart(C.bounce, m_CollisionDraws[0]),
                CurveAtStart(C.dampen, m_CollisionDraws[8]), CurveAtStart(C.lifetimeLoss, m_CollisionDraws[4]));
        }

        /// <summary>Completes the queued hit of the particle just integrated with what its step's
        /// remaining modules need.</summary>
        void CompletePendingCollision(float ageBefore, Vector3 before, bool existing, bool birthSubs, bool birthsInFinalStep, Vector3 eventSize)
        {
            ref var h = ref m_PendingCollisions[m_PendingCollisionCount - 1];
            h.ageBefore = ageBefore;
            h.before = before;
            h.existing = existing;
            h.birthSubs = birthSubs;
            h.birthsInFinalStep = birthsInFinalStep;
            h.eventSize = eventSize;
        }

        /// <summary>A collision curve read at time 0, whatever its mode (6000.0.71f1,
        /// tests/projects/particlerandom collision/curve, collision/curves).</summary>
        static float CurveAtStart(in ModuleCurve curve, float random) => curve.Evaluate(0f, random);

        /// <summary>Draws a collision pass's random values for <paramref name="hits"/> hits into
        /// <see cref="m_CollisionDraws"/>: for bounce, then lifetime loss, then dampen, one draw of
        /// each of the four lanes per group of four hits, hit j taking lane j mod 4 of group j / 4
        /// (6000.0.71f1, tests/projects/particlerandom collision/*). Returns the group count.</summary>
        int DrawCollisionValues(int hits)
        {
            EnsureModuleRandom();
            int groups = (hits + 3) >> 2;
            int span = groups * 4;
            if (m_CollisionDraws.Length < span * 3) m_CollisionDraws = new float[System.Math.Max(span * 3, m_CollisionDraws.Length * 2)];
            for (int curve = 0; curve < 3; curve++)
                for (int g = 0; g < groups; g++)
                    for (int lane = 0; lane < 4; lane++)
                        m_CollisionDraws[curve * span + g * 4 + lane] = m_CollisionRandom[lane].NextValue();
            return groups;
        }

        /// <summary>Ends a collision pass: draws its random values (also when nothing waited for
        /// them, so the generator keeps pace), answers the queued hits in order, then runs what
        /// follows a collision in their step (triggers, Birth sub-emitters). A newborn the hit
        /// kills is marked in <paramref name="marks"/>.</summary>
        void FlushCollisions(in StepContext c, SlotMark[] marks = null)
        {
            int hits = m_CollisionHits;
            m_CollisionHits = 0;
            int pending = m_PendingCollisionCount;
            m_PendingCollisionCount = 0;
            bool hasPending2D = m_HasPending2D;
            m_HasPending2D = false;
            if (hasPending2D) ResolveBatch2D(pending, c, ref hits);
            // Lookups the pass's window could serve come now (Unbound's choice, unmeasured: their
            // random draws follow the hits in slot order, and the Trigger module and Birth
            // sub-emitters of those particles run after the pass, after later slots').
            for (int k = 0; k < pending; k++)
            {
                ref var entry = ref m_PendingCollisions[k];
                if (!entry.lookup) continue;
                entry.lookup = false;
                entry.missed = !ResolveCacheLookup(ref entry, c);
                if (!entry.missed) hits++;
            }
            if (hits == 0 && pending == 0) return;
            int span = hits > 0 ? DrawCollisionValues(hits) * 4 : 0;
            bool random = CollisionDrawsRandom;
            var C = m_Collision;
            for (int k = 0, hit = 0; k < pending; k++)
            {
                var h = m_PendingCollisions[k];
                m_PendingCollisions[k].other = null;
                ref var p = ref m_Particles[h.slot];
                bool alive = true;
                if (!h.missed)
                {
                    alive = random
                        ? RespondToCollision(ref p, h, c, CurveAtStart(C.bounce, m_CollisionDraws[hit]),
                            CurveAtStart(C.dampen, m_CollisionDraws[2 * span + hit]), CurveAtStart(C.lifetimeLoss, m_CollisionDraws[span + hit]))
                        : RespondToCollision(ref p, h, c, CurveAtStart(C.bounce, 0f), CurveAtStart(C.dampen, 0f), CurveAtStart(C.lifetimeLoss, 0f));
                    hit++;
                }
                if (alive && m_Trigger.enabled) alive = Trigger(ref p, h.eventSize);
                if (!alive)
                {
                    if (!EndLifeInStep(ref p, h.existing) && marks != null) marks[h.slot] |= SlotMark.Dead;
                    continue;
                }
                if (h.birthSubs && (p.m_AgePercent < 100f || h.birthsInFinalStep))
                    BirthSubEmitters(ref p, h.ageBefore, p.m_StartLifetime - p.m_Lifetime, h.dt, h.before, in c.SimToWorld);
            }
        }

        /// <summary>Answers a hit: bounces and dampens the particle at the contact, moves it on for
        /// the rest of the step and takes the lifetime loss; false when the collision kills it.</summary>
        bool RespondToCollision(ref Particle p, in PendingCollision h, in StepContext c, float bounce, float dampen, float lifetimeLoss)
        {
            var C = m_Collision;
            if (C.sendCollisionMessages && h.other != null)
                m_CollisionEvents.Add((h.other, new ParticleCollisionEvent
                {
                    m_Intersection = c.SimToWorld.MultiplyPoint3x4(h.contact),
                    m_Normal = c.SimToWorld.MultiplyVector(h.normal).normalized,
                    m_Velocity = c.SimToWorld.MultiplyVector(h.velocity),
                    m_ColliderInstanceID = h.colliderId,
                }));
            // The rest of the movement, from the contact to where the step ended, and the whole
            // velocity (the particle's own and the animated part) bounce alike; the animated part
            // stays as it is, so the particle's own velocity takes the difference.
            p.m_Position = h.contact + Bounce(h.end - h.contact, h.normal, bounce, dampen);
            var bounced = Bounce(h.velocity, h.normal, bounce, dampen);
            p.m_Velocity = Mathf.Abs(h.speedModifier) > MinSpeedModifier ? bounced / h.speedModifier - p.m_AnimatedVelocity : Vector3.zero;
            p.m_AgePercent += lifetimeLoss * 100f;
            p.ExportLifetime();
            // Collision sub-emitters ("Spawns new particles when particles from the parent system
            // collide with something") emit from the particle as its step ends, bounced and moved
            // on, along its new direction, whether or not collision messages are sent (6000.0.71f1,
            // tests/projects/subemitters event/collision/*; the Scripting API's collision0/1 say
            // "at the locations of the collision", which the Editor's children do not show).
            // Unbound's choices (unmeasured): one emission per detected collision, also when the
            // collision then kills the particle (its Death sub-emitters fire as well), and the
            // lifetime it inherits is the one after the lifetime loss.
            if (m_SubEmitters.enabled) EventSubEmitters(ParticleSystemSubEmitterType.Collision, p, p.m_Position);
            // The kill by speed takes the speed it arrived with; the killed particle still bounced
            // (6000.0.71f1, tests/projects/particletrails pp/collision/speedkill).
            float speed2 = h.velocity.sqrMagnitude;
            if (speed2 < C.minKillSpeed * C.minKillSpeed || speed2 > C.maxKillSpeed * C.maxKillSpeed) return false;
            return p.m_AgePercent <= 100f;
        }

        /// <summary>Reflects <paramref name="x"/> on the plane of <paramref name="normal"/>, scales
        /// it by 1 − dampen and its normal part by the bounce.</summary>
        static Vector3 Bounce(Vector3 x, Vector3 normal, float bounce, float dampen)
        {
            x += normal * (Vector3.Dot(x, normal) * -2f);
            x *= 1f - dampen;
            return x - normal * Vector3.Dot(x, normal) * (1f - bounce);
        }

        /// <summary>Planes are half-spaces: the first plane in the module's list that the particle's
        /// sphere reaches into where the step ended, wherever it came from (behind the plane
        /// included), unless it moves along it. The contact is where the sphere touches it on the
        /// line of the particle's velocity (6000.0.71f1, tests/projects/particlerender
        /// collide/planes/*).</summary>
        bool PlaneContact(Vector3 end, Vector3 velocity, float radius, out Vector3 contact, out Vector3 normal, out GameObject other)
        {
            float speed = velocity.magnitude;
            var direction = speed > 0f ? velocity / speed : Vector3.zero;
            for (int i = 0; i < m_CollisionPlaneCount; i++)
            {
                var plane = m_CollisionPlanes[i];
                var n = new Vector3(plane.x, plane.y, plane.z);
                float distance = Vector3.Dot(n, end) + plane.w;
                if (distance > radius || Mathf.Abs(Vector3.Dot(n, direction)) < PlaneParallelCosine) continue;
                contact = end + velocity * ((radius - distance) / Vector3.Dot(velocity, n));
                normal = n;
                other = m_CollisionPlaneObjects[i];
                return true;
            }
            contact = normal = default;
            other = null;
            return false;
        }

        /// <summary>World collisions sweep from where the step's movement started to where it
        /// ended (see <see cref="SweepContact"/>), in world space; the closest hit is the contact.</summary>
        bool WorldContact(Vector3 end, Vector3 velocity, float radius, float dt, in StepContext c, out Vector3 contact, out Vector3 normal, out Collider hit)
        {
            contact = normal = default;
            var w1 = c.SimToWorld.MultiplyPoint3x4(end);
            var w0 = c.SimToWorld.MultiplyPoint3x4(end - velocity * dt);
            var move = w1 - w0;
            float length = move.magnitude;
            hit = null;
            if (!(length > MinSweepLength)) return false;
            if (!SweepContact(w0, move / length, length, radius, out var worldContact, out var worldNormal, out hit)) return false;
            contact = c.WorldToSimMatrix.MultiplyPoint3x4(worldContact);
            normal = c.WorldToSimMatrix.MultiplyVector(worldNormal).normalized;
            return true;
        }

        readonly Unbound.Runtime.Physics2DParticleQuery.Scratch m_Query2D = new Unbound.Runtime.Physics2DParticleQuery.Scratch();

        /// <summary>Resolves all queued 2D World collision entries of the current collision pass as
        /// one system-wide AABB query capped at <c>maxCollisionShapes</c> (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/particlerender collide/rules/2d/maxshapes and
        /// tests/projects/particlecollision2d). At Medium and Low quality only the querying window
        /// participates in the shape query and writes found planes into the voxel cache, after which
        /// non-querying entries resolve from that cache.</summary>
        void ResolveBatch2D(int pending, in StepContext c, ref int hits)
        {
            var C = m_Collision;
            bool cached = UsesCollisionCache;
            int maxShapes = C.maxCollisionShapes;
            m_Query2D.EnsureBatchCapacity(pending);
            var batch = m_Query2D.Batch;
            int batchCount = 0;
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
            float maxRadius = 0f;
            float voxel = cached ? CacheVoxel : 0f;

            for (int k = 0; k < pending; k++)
            {
                ref var entry = ref m_PendingCollisions[k];
                if (!entry.query2D) continue;
                entry.query2D = false;
                if (cached && !QueriesInPass(entry.slot))
                {
                    entry.lookup = true;
                    continue;
                }
                if (maxShapes <= 0)
                {
                    entry.missed = true;
                    continue;
                }
                var w1 = c.SimToWorld.MultiplyPoint3x4(entry.end);
                var w0 = c.SimToWorld.MultiplyPoint3x4(entry.end - entry.velocity * entry.dt);
                Vector3 dir = default;
                if (cached)
                {
                    var move = w1 - w0;
                    float length = move.magnitude;
                    if (!(length > MinSweepLength))
                    {
                        entry.missed = true;
                        continue;
                    }
                    dir = move / length;
                    w1 = w0 + dir * (CacheSweepVoxels * voxel);
                }
                float radius = CollisionRadius(entry.lookupSize);
                if (!float.IsFinite(w0.x) || !float.IsFinite(w0.y) || !float.IsFinite(w1.x) || !float.IsFinite(w1.y) || !float.IsFinite(radius))
                {
                    entry.missed = true;
                    continue;
                }
                batch[batchCount++] = new Unbound.Runtime.Physics2DParticleQuery.BatchEntry
                {
                    PendingIndex = k, W0 = w0, W1 = w1, Dir = dir, Radius = radius,
                };
                if (w0.x < minX) minX = w0.x;
                if (w1.x < minX) minX = w1.x;
                if (w0.y < minY) minY = w0.y;
                if (w1.y < minY) minY = w1.y;
                if (w0.x > maxX) maxX = w0.x;
                if (w1.x > maxX) maxX = w1.x;
                if (w0.y > maxY) maxY = w0.y;
                if (w1.y > maxY) maxY = w1.y;
                if (radius > maxRadius) maxRadius = radius;
            }
            if (batchCount == 0) return;

            int collected = Unbound.Runtime.Physics2DParticleQuery.CollectShapes(m_GameObject,
                new Vector2(minX - maxRadius, minY - maxRadius), new Vector2(maxX + maxRadius, maxY + maxRadius),
                C.collidesWith, MeetsDynamicColliders, maxShapes, m_Query2D);
            if (collected == 0)
            {
                for (int i = 0; i < batchCount; i++) m_PendingCollisions[batch[i].PendingIndex].missed = true;
                return;
            }

            for (int i = 0; i < batchCount; i++)
            {
                ref readonly var item = ref batch[i];
                ref var entry = ref m_PendingCollisions[item.PendingIndex];
                if (!Unbound.Runtime.Physics2DParticleQuery.ContactFromCandidates(
                        new Vector2(item.W0.x, item.W0.y), new Vector2(item.W1.x, item.W1.y), item.Radius, m_Query2D,
                        out var point, out var impact, out var n, out var hit))
                {
                    entry.missed = true;
                    continue;
                }
                var worldContact = new Vector3(point.x, point.y, item.W0.z);
                var worldNormal = new Vector3(n.x, n.y, 0f);
                if (C.colliderForce > 0f)
                    ApplyColliderForce2D(hit.attachedRigidbody, new Vector2(item.W1.x - item.W0.x, item.W1.y - item.W0.y), impact, n, item.Radius, entry.dt);
                var simContact = c.WorldToSimMatrix.MultiplyPoint3x4(worldContact);
                var simNormal = c.WorldToSimMatrix.MultiplyVector(worldNormal).normalized;
                if (cached)
                {
                    var plane = new CachedPlane { point = simContact, normal = simNormal, collider = hit };
                    m_PlaneCache[KeyOf(item.W0, item.Dir, voxel)] = plane;
                    if (!CrossesPlane(plane, entry.end, entry.velocity, entry.dt, out entry.contact, out entry.normal, out var crossedHit))
                    {
                        entry.missed = true;
                        continue;
                    }
                    entry.other = CollisionReceiver(crossedHit);
                    entry.colliderId = crossedHit != null ? crossedHit.GetInstanceID() : 0;
                    hits++;
                }
                else
                {
                    entry.contact = simContact;
                    entry.normal = simNormal;
                    entry.other = CollisionReceiver(hit);
                    entry.colliderId = hit != null ? hit.GetInstanceID() : 0;
                    hits++;
                }
            }
        }

        /// <summary>A particle's step against 2D colliders (Collision2D; see <see cref="Query2D"/>).</summary>
        bool WorldContact2D(Vector3 end, Vector3 velocity, float radius, float dt, in StepContext c, out Vector3 contact, out Vector3 normal, out Collider2D hit)
        {
            contact = normal = default;
            var w0 = c.SimToWorld.MultiplyPoint3x4(end - velocity * dt);
            if (!Query2D(w0, c.SimToWorld.MultiplyPoint3x4(end), radius, dt, out var worldContact, out var worldNormal, out hit)) return false;
            contact = c.WorldToSimMatrix.MultiplyPoint3x4(worldContact);
            normal = c.WorldToSimMatrix.MultiplyVector(worldNormal).normalized;
            return true;
        }

        /// <summary>A particle's circle moving from <paramref name="w0"/> to <paramref name="w1"/>
        /// (world space) against 2D colliders: in the XY plane, colliders at any depth (see
        /// <see cref="Unbound.Runtime.Physics2DParticleQuery"/>). The contact keeps the depth the
        /// movement started at; the normal lies in the plane. A Dynamic body hit is pushed as
        /// <see cref="ApplyColliderForce2D"/> says, from this movement (Unity 6000.0.71f1,
        /// tests/projects/particlerender collide/world2d/*).</summary>
        bool Query2D(Vector3 w0, Vector3 w1, float radius, float dt, out Vector3 contact, out Vector3 normal, out Collider2D hit)
        {
            contact = normal = default;
            var C = m_Collision;
            var start = new Vector2(w0.x, w0.y);
            bool found = Unbound.Runtime.Physics2DParticleQuery.Contact(m_GameObject, start, new Vector2(w1.x, w1.y), radius, C.collidesWith,
                MeetsDynamicColliders, C.maxCollisionShapes, m_Query2D, out var point, out var impact, out var n, out hit, out bool truncated);
            if (truncated) ReportUnsupported("2D World collision with more than maxCollisionShapes colliders near a system's particles");
            if (!found) return false;
            contact = new Vector3(point.x, point.y, w0.z);
            normal = new Vector3(n.x, n.y, 0f);
            if (C.colliderForce > 0f) ApplyColliderForce2D(hit.attachedRigidbody, new Vector2(w1.x - w0.x, w1.y - w0.y), impact, n, radius, dt);
            return true;
        }

        /// <summary>colliderForce against a Dynamic Rigidbody2D: the particle pushes the body with
        /// a force along its movement in the plane, applied for the body's next physics step at the
        /// point of the particle's circle nearest the surface where the step met it
        /// (<paramref name="impact"/>, before the push out); the force is multiplied by the
        /// cosine of the angle between the movement and the surface (zero when moving away), by the
        /// particle's planar speed and by its circle's area, as their flags ask; a force of zero or
        /// less pushes nothing (Unity 6000.0.71f1, tests/projects/particlerender
        /// collide/world2d/force_*).</summary>
        void ApplyColliderForce2D(Rigidbody2D body, Vector2 move, Vector2 impact, Vector2 normal, float radius, float dt)
        {
            if (body == null || body.bodyType != RigidbodyType2D.Dynamic) return;
            var C = m_Collision;
            var velocity = move / dt;
            float speed = velocity.magnitude;
            var direction = speed > 0f ? velocity * (1f / speed) : Vector2.zero;
            float force = C.colliderForce;
            if (C.multiplyColliderForceByCollisionAngle) force *= Mathf.Max(0f, -Vector2.Dot(direction, normal));
            if (C.multiplyColliderForceByParticleSpeed) force *= speed;
            if (C.multiplyColliderForceByParticleSize) force *= Mathf.PI * radius * radius;
            body.AddForceAtPosition(direction * force, impact - normal * radius, ForceMode2D.Force);
        }

        /// <summary>Sweeps a particle's sphere from <paramref name="from"/> along
        /// <paramref name="direction"/> for <paramref name="length"/> (world space; see
        /// <see cref="WorldSweepShrink"/>) to the closest collider: its contact and normal. A
        /// sphere that starts inside a collider meets it where it touches the collider from
        /// outside, and bounces straight back.</summary>
        bool SweepContact(Vector3 from, Vector3 direction, float length, float radius, out Vector3 contact, out Vector3 normal, out Collider hit)
        {
            contact = normal = default;
            float shrink = radius * WorldSweepShrink;
            float sweepRadius = radius - shrink;
            if (!(sweepRadius > MinSweepRadius)) sweepRadius = MinSweepRadius;
            // The system's own physics scene (collide/rules/3d/local, local_split).
            float distance;
            Vector3 hitNormal;
            using (PhysicsQueries.In(Unbound.Runtime.PhysicsWorld.SpaceOf(m_GameObject)))
                if (!PhysicsQueries.ParticleSweep(from, sweepRadius, direction, length + shrink, m_Collision.collidesWith, MeetsDynamicColliders,
                        out distance, out hitNormal, out hit))
                    return false;
            if (distance > 0f)
            {
                contact = from + direction * (distance - shrink);
                normal = hitNormal;
            }
            else
            {
                // Pushed out by the penetration depth to where it touches the collider from
                // outside; the normal (as the collision event reports it) points into the
                // collider (6000.0.71f1, tests/projects/particlerender collide/events/inside).
                contact = from - hitNormal * (distance - shrink);
                normal = -hitNormal;
            }
            return true;
        }

        /// <summary>A particle's collision radius: half its largest size axis times the radius scale.</summary>
        float CollisionRadius(Vector3 size) => Mathf.Max(size.x, Mathf.Max(size.y, size.z)) * (m_Collision.radiusScale * 0.5f);

        /// <summary>Whether a World collision meets dynamic colliders: with enableDynamicColliders at
        /// High quality only, Medium and Low being the "Static Colliders" qualities (6000.0
        /// Manual). In 3D a collider of any Rigidbody, Kinematic too, is dynamic; in 2D a collider of
        /// a Dynamic Rigidbody2D (Unity 6000.0.71f1, tests/projects/particlerender
        /// collide/rules/*, collide/world2d/force_speed_medium). Bodies that are passed take no
        /// collider force.</summary>
        bool MeetsDynamicColliders => m_Collision.enableDynamicColliders && m_Collision.quality == ParticleSystemCollisionQuality.High;

        /// <summary>Volume of a sphere per cubed radius (4π/3): a particle's size factor.</summary>
        const float SphereVolumePerCubedRadius = 4f * Mathf.PI / 3f;

        /// <summary>colliderForce: a particle that hits a collider of a Rigidbody pushes it at the
        /// contact, along the particle's velocity, with the force for one physics step; the force
        /// is multiplied by the cosine of the angle between the velocity and the contact normal,
        /// negated and at least zero (a particle starting inside the body and moving deeper pushes
        /// nothing: force/rules/angle_inside), by the particle's speed and by the volume of the sphere of its collision
        /// radius, as their flags ask; a force of zero or less pushes nothing (Unity 6000.0.71f1,
        /// tests/projects/particlerender force/*, force/rules/*). Kinematic bodies do not move.</summary>
        void ApplyColliderForce(Rigidbody body, Vector3 contact, Vector3 normal, Vector3 velocity, float radius, in StepContext c)
        {
            var C = m_Collision;
            if (body == null || body.isKinematic || !(C.colliderForce > 0f)) return;
            var worldVelocity = c.SimToWorld.MultiplyVector(velocity);
            float speed = worldVelocity.magnitude;
            if (!(speed > 0f)) return;
            var direction = worldVelocity / speed;
            float force = C.colliderForce;
            if (C.multiplyColliderForceByCollisionAngle)
                force *= Mathf.Max(0f, -Vector3.Dot(direction, c.SimToWorld.MultiplyVector(normal).normalized));
            if (C.multiplyColliderForceByParticleSpeed) force *= speed;
            if (C.multiplyColliderForceByParticleSize) force *= SphereVolumePerCubedRadius * radius * radius * radius;
            body.AddForceAtPosition(direction * force, c.SimToWorld.MultiplyPoint3x4(contact), ForceMode.Force);
        }

        /// <summary>The systems handing a Collision or Trigger event of one of their particles
        /// to their sub-emitters, innermost last.</summary>
        static readonly List<ParticleSystem> s_EventSubEmitting = new List<ParticleSystem>();

        /// <summary>A Collision or Trigger event of <paramref name="parent"/>: each of its
        /// sub-emitters of <paramref name="type"/> emits its first burst at
        /// <paramref name="position"/> (simulation space), with the Death/Manual path's
        /// emitProbability roll, burst count and inherited properties, the rest of the particle as
        /// it is now.</summary>
        void EventSubEmitters(ParticleSystemSubEmitterType type, in Particle parent, Vector3 position)
        {
            if (!HasSubEmitters(type)) return;
            var at = parent;
            at.m_Position = position;
            // The event comes from inside a particle's step, which holds a reference into this
            // system's buffer: a chain of Collision/Trigger sub-emitters that leads back here (a
            // self, direct or indirect cycle made only of such links, possible only through
            // scripts) would grow that buffer under it, so it does not emit. Only those links are
            // seen: a cycle that closes through a Birth link is not caught, the same hazard pure
            // Birth cycles already have.
            s_EventSubEmitting.Add(this);
            try
            {
                foreach (var e in m_SubEmitters.emitters)
                {
                    if (e.type != type || e.system == null) continue;
                    if (s_EventSubEmitting.Contains(e.system))
                    {
                        ReportUnsupported("collision/trigger sub-emitter cycle (a sub-emitter that leads back to a system emitting it)");
                        continue;
                    }
                    var child = e.system;
                    // As TriggerSubEmitterAt: never itself or a destroyed object, and the same
                    // stable emitProbability roll owned by the parent particle.
                    if (child == this || child.m_GameObject == null) continue;
                    if (e.emitProbability <= 0f || e.emitProbability < 1f && ModuleValue(parent.m_RandomSeed, 1520730008u) > e.emitProbability) continue;
                    // SubEmittersModule.collision0/1 (6000.0): only the first burst (see
                    // EventBurstCount, whose count rule is measured for Death and Manual). The Manual
                    // lists Trigger among the conditions that "support only a single burst" without
                    // saying what happens with more; Unbound's choice (unmeasured): Trigger follows the
                    // Collision rule, and says so once.
                    if (type == ParticleSystemSubEmitterType.Trigger && child.m_Emission.bursts.Count > 1)
                        ReportUnsupported("trigger sub-emitter bursts after the first (Unbound emits only the first, the rule Unity documents for Collision)");
                    int count = child.EventBurstCount(parent.m_RandomSeed, EventSeed);
                    if (count <= 0) continue;
                    // In the frame's update the children come after every system has updated, as
                    // Death children do: not aged in the frame they are born in (6000.0.71f1,
                    // tests/projects/particlerender birthstart/events02).
                    if (m_Prewarming)
                    {
                        if (PrewarmKeeps(child)) child.EmitFromParent(this, ref at, e.properties, count, 0f, eventEmission: true);
                    }
                    else if (ParticleSystemManager.Updating)
                        ParticleSystemManager.HoldEventEmission(new ParticleSystemManager.EventEmission
                        {
                            child = child, parentSystem = this, parent = at, properties = e.properties, count = count,
                        });
                    else child.EmitFromParent(this, ref at, e.properties, count, 0f, eventEmission: true, eventCatchup: EventCatchup);
                }
            }
            finally { s_EventSubEmitting.RemoveAt(s_EventSubEmitting.Count - 1); }
        }

        /// <summary>The particles of the frame's trigger events by type, for OnParticleTrigger and
        /// GetTriggerParticles (filled in the player loop only, measured).</summary>
        internal readonly List<Particle>[] m_TriggerParticles = { new List<Particle>(), new List<Particle>(), new List<Particle>(), new List<Particle>() };
        /// <summary>Per event type and entry, where the entry's colliders start in
        /// <see cref="m_TriggerColliders"/> (GetTriggerParticles' ColliderData).</summary>
        internal readonly List<int>[] m_TriggerColliderStarts = { new List<int>(), new List<int>(), new List<int>(), new List<int>() };
        internal readonly List<Component>[] m_TriggerColliders = { new List<Component>(), new List<Component>(), new List<Component>(), new List<Component>() };
        internal bool m_CollectTriggers;
        static readonly Collider[] s_Overlaps = new Collider[64];
        /// <summary>The colliders the particle being classified is inside, in the Trigger module's
        /// order, as its collider query mode asks (none, the first, all).</summary>
        readonly List<Component> m_TriggerHits = new List<Component>();

        internal void ClearTriggerEvents()
        {
            for (int type = 0; type < m_TriggerParticles.Length; type++)
            {
                m_TriggerParticles[type].Clear();
                m_TriggerColliderStarts[type].Clear();
                m_TriggerColliders[type].Clear();
            }
        }

        /// <summary>Classifies the particle against cached collider geometry, then applies the
        /// trigger actions. False when an action kills it. <paramref name="size"/>: as
        /// <see cref="Collide"/>'s.</summary>
        bool Trigger(ref Particle p, Vector3 size)
        {
            var T = m_Trigger;
            // A module without a collider reports no event, Outside included (6000.0.71f1,
            // tests/projects/destroyphases OnAnimatorMove/OnAnimatorIK: the only slot holds no
            // collider, and no OnParticleTrigger comes).
            bool anyCollider = false;
            foreach (var c in T.colliders)
                if (c != null) { anyCollider = true; break; }
            if (!anyCollider) return true;
            var toWorld = SimulationToWorld();
            var world = toWorld.MultiplyPoint3x4(p.m_Position);
            // The particle sweeps the step's movement: a collider counts when the sphere moving
            // from where the step started to where it ended touches it (6000.0.71f1: sphere
            // colliders through the measured path of SPHERE_MECHANISM.md; other colliders as a
            // capsule overlap, tests/projects/particletriggerapi, where a particle leaving a box
            // is still inside in the step it crosses the face).
            var start = toWorld.MultiplyPoint3x4(p.m_Position - (p.m_Velocity + p.m_AnimatedVelocity) * m_LastStepDt);
            float sphereRadius = (T.radiusScale * 0.5f) * Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            // Only the layers of the module's other colliders, so unrelated colliders do not fill
            // the result buffer.
            int layers = 0;
            foreach (var c in T.colliders)
                if (c != null && !(c is SphereCollider)) layers |= 1 << c.gameObject.layer;
            int n = layers != 0 ? Physics.OverlapCapsuleNonAlloc(start, world, sphereRadius, s_Overlaps, layers, QueryTriggerInteraction.Collide) : 0;
            // Which colliders hold it, in the module's order: the first decides inside, the query
            // mode how many more ColliderData lists (6000.0.71f1, tests/projects/particletriggerapi:
            // Disabled none, One the first in the list, All every one).
            var mode = T.colliderQueryMode;
            m_TriggerHits.Clear();
            bool inside = false, spheresPrepared = false;
            var colliders = T.colliders;
            for (int ci = 0; ci < colliders.Count; ci++)
            {
                var c = colliders[ci];
                if (c == null) continue;
                bool hit = false;
                if (c is SphereCollider sphere)
                {
                    if (!sphere.m_Registered || sphere.m_Shape == 0) continue;
                    if (!spheresPrepared)
                    {
                        Unbound.Runtime.PhysicsWorld.PrepareQuery();
                        spheresPrepared = true;
                    }
                    hit = SphereTriggerOverlap(start, world, sphereRadius, sphere);
                }
                else
                    for (int i = 0; i < n; i++)
                        if (ReferenceEquals(c, s_Overlaps[i])) { hit = true; break; }
                if (!hit) continue;
                inside = true;
                if (mode == ParticleSystemColliderQueryMode.Disabled) break;
                m_TriggerHits.Add(c);
                if (mode == ParticleSystemColliderQueryMode.One) break;
            }
            bool was = (p.m_Flags & Particle.FlagInsideTrigger) != 0;
            if (inside) p.m_Flags |= Particle.FlagInsideTrigger;
            else p.m_Flags &= ~Particle.FlagInsideTrigger;
            if (!Act(ref p, inside ? T.inside : T.outside, inside ? ParticleSystemTriggerEventType.Inside : ParticleSystemTriggerEventType.Outside)) return false;
            if (inside && !was && !Act(ref p, T.enter, ParticleSystemTriggerEventType.Enter)) return false;
            if (!inside && was && !Act(ref p, T.exit, ParticleSystemTriggerEventType.Exit)) return false;
            return true;
        }

        static bool SphereTriggerOverlap(Vector3 start, Vector3 end, float radius, SphereCollider sphere)
        {
            // Bounds come from the cached shape and actor, with native inflation 1. The fixed
            // particle bounds pad is the literal 0x3727c5ac in FindParticleOverlaps, not a
            // public-query contact offset. Keep midpoint/extents float operation order.
            var bounds = sphere.bounds;
            var half = (end - start) * 0.5f;
            var midpoint = start + half;
            var pe = new Vector3(Mathf.Abs(half.x) + radius, Mathf.Abs(half.y) + radius, Mathf.Abs(half.z) + radius);
            float pad = System.BitConverter.Int32BitsToSingle(0x3727c5ac);
            var ce = bounds.extents + Vector3.one * pad;
            var offset = midpoint - bounds.center;
            if (!(Mathf.Abs(offset.x) <= pe.x + ce.x && Mathf.Abs(offset.y) <= pe.y + ce.y && Mathf.Abs(offset.z) <= pe.z + ce.z)) return false;

            // m_ShapeMatrix is collider-to-body, never a world pose. Query the cached actor
            // and use the same local sphere geometry as CreateShape after PrepareQuery.
            var body = Unbound.Box3D.B3.ua3_shape_body(sphere.m_Shape);
            Unbound.Box3D.B3.ua3_body_get_transform(body, out var position, out var rotation);
            var center = position + rotation * sphere.m_ShapeMatrix.MultiplyPoint3x4(sphere.m_Center);
            var scale = Collider.AxisScales(sphere.m_ShapeMatrix);
            float colliderRadius = Mathf.Max(1e-4f, Mathf.Abs(sphere.m_Radius) * Mathf.Max(scale.x, Mathf.Max(scale.y, scale.z)));
            return SphereTriggerSweep(start, end, radius, center, colliderRadius);
        }

        // Boolean portion of GuSweepSphereSphere.cpp, including the a == 0 branch. This
        // stays local to particle sphere triggers; public Physics query semantics differ.
        static bool SphereTriggerSweep(Vector3 start, Vector3 end, float radius, Vector3 center, float colliderRadius)
        {
            var delta = end - start;
            float length = Mathf.Sqrt(delta.x * delta.x + (delta.y * delta.y + delta.z * delta.z));
            var direction = length > 1e-15f ? delta / length : Vector3.up;
            var motion = direction * length;
            var relative = (start + motion) - start;
            var separation = start - center;
            float a = SphereTriggerDot(relative, relative);
            float b = 2f * SphereTriggerDot(relative, separation);
            float sum = colliderRadius + radius;
            float c = SphereTriggerDot(separation, separation) - sum * sum;
            if (c <= 0f || a == 0f) return true;
            float q = b * b - (4f * a) * c;
            if (!(q >= 0f)) return false;
            float root = Mathf.Sqrt(q);
            float divisor = 1f / (2f * a);
            float u0 = (-b + root) * divisor;
            float u1 = (-b - root) * divisor;
            return !(Mathf.Max(u0, u1) < 0f || Mathf.Min(u0, u1) > 1f);
        }

        static float SphereTriggerDot(Vector3 a, Vector3 b) => (a.y * b.y + a.x * b.x) + a.z * b.z;

        bool Act(ref Particle p, ParticleSystemOverlapAction action, ParticleSystemTriggerEventType type)
        {
            // Trigger sub-emitters spawn "when particles from the parent system pass conditions
            // in the Trigger Module" (the Manual: "when a parent particle interacts with a
            // trigger volume"). Unbound's choices (unmeasured): a condition is passed when the
            // particle meets an Inside, Outside, Enter or Exit condition whose action is not
            // Ignore (Callback or Kill), each time the trigger evaluation finds it (once per
            // internal step, and once for each such condition met in that step), at the
            // particle's position, before a Kill takes it, and whether or not this update
            // collects the OnParticleTrigger lists.
            if (action != ParticleSystemOverlapAction.Ignore && m_SubEmitters.enabled)
                EventSubEmitters(ParticleSystemSubEmitterType.Trigger, p, p.m_Position);
            if (action == ParticleSystemOverlapAction.Kill) return false;
            if (action == ParticleSystemOverlapAction.Callback && m_CollectTriggers)
            {
                StampTriggerSerial(ref p);
                m_TriggerParticles[(int)type].Add(p);
                // Outside and Exit have no colliders (their ColliderData query throws).
                var colliders = m_TriggerColliders[(int)type];
                m_TriggerColliderStarts[(int)type].Add(colliders.Count);
                if (type == ParticleSystemTriggerEventType.Inside || type == ParticleSystemTriggerEventType.Enter)
                    colliders.AddRange(m_TriggerHits);
            }
            return true;
        }

        // Trigger entry identity, for SetTriggerParticles. Each entry is a copy of a live
        // particle; the write-back goes to that particle wherever it is by then (removals move
        // particles, emission and SetParticles add or replace them). Act stamps the live
        // particle with a per-system serial in bits 11-31 of its flags (the Particle.Flag*
        // constants use bits 0-10), so the stamp moves with it through swap-back removal and
        // SetParticles round trips, a reused slot loses it (InitParticle starts from default),
        // and the entry's copy carries it. Serials run 1..TriggerSerialCount, wrapping, and
        // only those handed out since the lists were last cleared are current. A new collection
        // first strips every live particle's serial, so a particle not listed in it carries
        // none, even once the counter has wrapped back to the serial it was given earlier.
        const int TriggerSerialShift = 11;
        internal const uint TriggerSerialMask = 0xFFFFF800u;
        internal const uint TriggerSerialCount = 0x1FFFFFu;
        uint m_TriggerSerialNext = 1;
        /// <summary>The first serial of the entries now in <see cref="m_TriggerParticles"/>.</summary>
        uint m_TriggerSerialStart = 1;

        static uint TriggerSerialOf(in Particle p) => (p.m_Flags & TriggerSerialMask) >> TriggerSerialShift;

        bool IsCurrentTriggerSerial(uint serial)
        {
            if (serial == 0) return false;
            uint span = (m_TriggerSerialNext + TriggerSerialCount - m_TriggerSerialStart) % TriggerSerialCount;
            return (serial + TriggerSerialCount - m_TriggerSerialStart) % TriggerSerialCount < span;
        }

        /// <summary>Gives the live particle a serial for this collection, keeping the one it was
        /// already given in it (the same particle can be listed by several events and steps).</summary>
        void StampTriggerSerial(ref Particle p)
        {
            bool first = true;
            foreach (var list in m_TriggerParticles)
                if (list.Count > 0) { first = false; break; }
            // FrameUpdate cleared the lists: a new collection, earlier serials are stale. Strip
            // them all (the particle being listed included, wherever it is), so after a wrap a
            // reissued serial can only be on the particle it is reissued to. A serial an older
            // GetParticles copy brings back through SetParticles stays outside the window
            // until the counter wraps.
            if (first)
            {
                m_TriggerSerialStart = m_TriggerSerialNext;
                for (int i = 0; i < m_Count; i++) m_Particles[i].m_Flags &= ~TriggerSerialMask;
                p.m_Flags &= ~TriggerSerialMask;
            }
            if (IsCurrentTriggerSerial(TriggerSerialOf(p))) return;
            p.m_Flags = (p.m_Flags & ~TriggerSerialMask) | (m_TriggerSerialNext << TriggerSerialShift);
            m_TriggerSerialNext = m_TriggerSerialNext == TriggerSerialCount ? 1 : m_TriggerSerialNext + 1;
        }

        /// <summary>Per event type, the live slot of each entry (-1: its particle is gone), as
        /// <see cref="ResolveTriggerSlots"/> last found them.</summary>
        readonly List<int> m_TriggerSlots = new List<int>();
        readonly Dictionary<uint, int> m_TriggerSlotOf = new Dictionary<uint, int>();

        /// <summary>Finds the live slot of each <paramref name="type"/> entry by its serial (slots
        /// move as particles are removed or written, also inside the callback).</summary>
        void ResolveTriggerSlots(ParticleSystemTriggerEventType type)
        {
            m_TriggerSlotOf.Clear();
            for (int i = 0; i < m_Count; i++)
            {
                // An orphaned trail is no longer a particle.
                if (m_Particles[i].IsTrailCarrier) continue;
                uint serial = TriggerSerialOf(m_Particles[i]);
                if (IsCurrentTriggerSerial(serial)) m_TriggerSlotOf.TryAdd(serial, i);
            }
            m_TriggerSlots.Clear();
            // A slot whose particle a write-back replaced with another particle (another seed)
            // no longer holds the listed one (measured: write/subset, the entry is not returned).
            foreach (var entry in m_TriggerParticles[(int)type])
                m_TriggerSlots.Add(m_TriggerSlotOf.TryGetValue(TriggerSerialOf(entry), out int slot)
                    && m_Particles[slot].m_RandomSeed == entry.m_RandomSeed ? slot : -1);
        }

        /// <summary>GetTriggerParticles: the particles of a trigger event as they are now (a write
        /// back to one event's list shows in another's read after it), without those no longer
        /// there (6000.0.71f1, tests/projects/particletriggerapi write/*). Leaves
        /// <see cref="m_TriggerSlots"/> resolved for the collider data.</summary>
        internal int ReadTriggerParticles(ParticleSystemTriggerEventType type, List<Particle> particles)
        {
            var entries = m_TriggerParticles[(int)type];
            particles?.Clear();
            ResolveTriggerSlots(type);
            int n = 0;
            if (entries.Count > 0) MaterializeAxisOfRotation();
            for (int k = 0; k < entries.Count; k++)
            {
                int slot = m_TriggerSlots[k];
                if (slot < 0) continue;
                particles?.Add(m_Particles[slot]);
                n++;
            }
            return n;
        }

        /// <summary>The collider data of the entries <see cref="ReadTriggerParticles"/> just
        /// returned, in the same order.</summary>
        internal ColliderData TriggerColliderData(ParticleSystemTriggerEventType type)
        {
            var starts = m_TriggerColliderStarts[(int)type];
            var colliders = m_TriggerColliders[(int)type];
            int n = 0, total = 0;
            for (int k = 0; k < m_TriggerSlots.Count; k++)
            {
                if (m_TriggerSlots[k] < 0) continue;
                n++;
                total += (k + 1 < starts.Count ? starts[k + 1] : colliders.Count) - starts[k];
            }
            var data = new ColliderData { colliders = new Component[total], colliderIndices = new int[total], particleStartIndices = new int[n] };
            int i = 0, c = 0;
            for (int k = 0; k < m_TriggerSlots.Count; k++)
            {
                if (m_TriggerSlots[k] < 0) continue;
                data.particleStartIndices[i++] = c;
                int end = k + 1 < starts.Count ? starts[k + 1] : colliders.Count;
                for (int j = starts[k]; j < end; j++)
                {
                    data.colliders[c] = colliders[j];
                    data.colliderIndices[c] = c;
                    c++;
                }
            }
            return data;
        }

        /// <summary>SetTriggerParticles: writes particles[0, count) whole to the live particles of
        /// the <paramref name="type"/> entries [offset, offset + count), through SetParticles'
        /// write path (6000.0 Scripting API: "Write modified particles back to the Particle
        /// System, during a call to OnParticleTrigger"; offset is "the offset into the
        /// destination particle array"). The lists exist only during the callback, so elsewhere
        /// nothing is written and nothing is logged (measured). With an offset and count
        /// (<paramref name="whole"/> false) the Editor throws unless offset + count is smaller
        /// than the list's size (measured: offset 1 and count 2 throw for 3 particles and write
        /// for 4, the first two of the list into the second and third particles). Entries whose
        /// particle a trigger Kill ended write nothing (Unbound's choice).</summary>
        internal void WriteBackTriggerParticles(ParticleSystemTriggerEventType type, List<Particle> particles, int offset, int count, bool whole)
        {
            if (particles == null) throw new System.ArgumentNullException(nameof(particles));
            if (!whole && (offset < 0 || count < 0 || offset + count >= particles.Count))
                throw new System.ArgumentOutOfRangeException(nameof(count), "offset+count should be smaller than the size of the particles list.");
            ResolveTriggerSlots(type);
            // Positions count in the list GetTriggerParticles returns now, which leaves out the
            // entries whose particle is gone (Unbound's choice: the Editor's mapping for a list
            // with gone entries is unmeasured).
            int live = 0;
            for (int k = 0; k < m_TriggerSlots.Count; k++)
                if (m_TriggerSlots[k] >= 0) m_TriggerSlots[live++] = m_TriggerSlots[k];
            count = System.Math.Min(count, live - offset);
            if (count <= 0) return;
            if (m_TriggerWriteSlots.Length < count)
            {
                m_TriggerWriteSlots = new int[count];
                m_TriggerWriteValues = new Particle[count];
            }
            int n = 0;
            for (int k = 0; k < count; k++)
            {
                int slot = m_TriggerSlots[offset + k];
                // A particle a trigger Kill ended in this update stays dead (Unbound's choice,
                // unmeasured).
                if ((m_Particles[slot].m_Flags & Particle.FlagKilled) != 0) continue;
                // The slot keeps its own listing: the written particle takes its trigger serial.
                var value = particles[k];
                value.m_Flags = (value.m_Flags & ~TriggerSerialMask) | (m_Particles[slot].m_Flags & TriggerSerialMask);
                m_TriggerWriteSlots[n] = slot;
                m_TriggerWriteValues[n++] = value;
            }
            WriteParticlesAt(m_TriggerWriteSlots, m_TriggerWriteValues, n);
        }

        int[] m_TriggerWriteSlots = System.Array.Empty<int>();
        Particle[] m_TriggerWriteValues = System.Array.Empty<Particle>();

        /// <summary>Sends OnParticleTrigger when the update listed particles; the lists are
        /// empty again once it returns (GetTriggerParticles elsewhere finds none: measured).</summary>
        internal void SendTriggerMessage()
        {
            if (m_GameObject == null) return;
            try
            {
                foreach (var list in m_TriggerParticles)
                    if (list.Count > 0)
                    {
                        Messaging.SendFast(m_GameObject, "OnParticleTrigger");
                        return;
                    }
            }
            finally { ClearTriggerEvents(); }
        }

        static readonly HashSet<GameObject> s_CollisionMessageTargets = new HashSet<GameObject>();

        /// <summary>Sends the frame's OnParticleCollision messages: to this system's scripts and to
        /// the object hit, once per object.</summary>
        internal void SendCollisionMessages()
        {
            if (m_CollisionEvents.Count == 0 || m_GameObject == null) return;
            var seen = s_CollisionMessageTargets;
            seen.Clear();
            foreach (var (other, _) in m_CollisionEvents)
            {
                if (other == null || !seen.Add(other)) continue;
                Messaging.Send(m_GameObject, "OnParticleCollision", other, SendMessageOptions.DontRequireReceiver, out _);
                if (other != m_GameObject)
                    Messaging.Send(other, "OnParticleCollision", m_GameObject, SendMessageOptions.DontRequireReceiver, out _,
                        includeInactive: Compat.ParticleCollisionVoxelCacheMeasured);
            }
        }

        /// <summary>The system has finished a simulation step since it was made or restarted:
        /// force-field vector fields act from its second step on, whether or not it had particles
        /// (6000.0.71f1, tests/projects/particlecollision field/pullstep, late, rate and shared: a
        /// particle emitted later is moved in its first step; a fresh system in a field another
        /// system already used is not, in its first step).</summary>
        bool m_SteppedOnce;

        /// <summary>Applies field acceleration and the measured sequential velocity relaxation.
        /// Rotation targets a constant tangential speed, rather than an angular acceleration.</summary>
        void ApplyForceFields(ref Particle p, ref Vector3 velocity, float age, Quaternion worldToSim, float dt)
        {
            var X = m_ExternalForces;
            var toWorld = SimulationToWorld();
            var world = toWorld.MultiplyPoint3x4(p.m_Position);
            var total = Vector3.zero;
            float multiplier = X.multiplierCurve.Evaluate(age, R.Value(p.m_RandomSeed, R.Force + 8));
            bool rotated = false;
            foreach (var field in ParticleSystemForceField.FindAll())
            {
                if (field == null || !field.isActiveAndEnabled || !Influences(field)) continue;
                var t = field.transform;
                var local = t.InverseTransformPoint(world);
                if (!field.Contains(local)) continue;
                float r = R.Value(p.m_RandomSeed, R.Force + 7);
                var direction = new Vector3(field.m_DirectionX.Evaluate(age, r), field.m_DirectionY.Evaluate(age, r), field.m_DirectionZ.Evaluate(age, r));
                var accel = t.rotation * direction;
                float gravity = field.m_Gravity.Evaluate(age, r);
                if (gravity != 0f)
                {
                    float focus = Mathf.Clamp01(field.gravityFocus);
                    Vector3 toCenter;
                    if (focus <= 0f)
                    {
                        toCenter = t.position - world;
                    }
                    else
                    {
                        float end = Mathf.Max(0f, field.endRange);
                        Vector3 focusLocal = Vector3.zero;
                        switch (field.shape)
                        {
                            case ParticleSystemForceFieldShape.Cylinder:
                            {
                                var radial = new Vector2(local.x, local.z);
                                float mag = radial.magnitude;
                                if (mag > 1e-6f)
                                {
                                    float scale = focus * end / mag;
                                    focusLocal = new Vector3(radial.x * scale, 0f, radial.y * scale);
                                }
                                break;
                            }
                            case ParticleSystemForceFieldShape.Box:
                            {
                                float maxAbs = Mathf.Max(Mathf.Abs(local.x), Mathf.Max(Mathf.Abs(local.y), Mathf.Abs(local.z)));
                                if (maxAbs > 1e-6f)
                                    focusLocal = local * (focus * end / maxAbs);
                                break;
                            }
                            default:
                            {
                                float mag = local.magnitude;
                                if (mag > 1e-6f)
                                    focusLocal = local * (focus * end / mag);
                                break;
                            }
                        }
                        toCenter = t.TransformPoint(focusLocal) - world;
                    }
                    if (toCenter.sqrMagnitude > 1e-12f) accel += toCenter.normalized * (gravity * 30f);
                }
                float distance = field.RotationCurveTime(local);
                ref readonly var speedCurve = ref field.m_RotationSpeed;
                ref readonly var attractionCurve = ref field.m_RotationAttraction;
                float rotationSpeed = speedCurve.Evaluate(distance, r);
                float attraction = attractionCurve.Evaluate(distance, r);
                if (rotationSpeed != 0f && attraction != 0f && multiplier > 0f)
                {
                    // Native applies the field's direction/gravity first, then relaxes the
                    // stored velocity toward its tangent. The multiplier scales both curves.
                    // Neither the blend nor signed attraction is clamped.
                    velocity += worldToSim * ((total + accel) * (multiplier * dt));
                    total = accel = Vector3.zero;
                    Vector3 localTangent;
                    var rotRand = field.rotationRandomness;
                    if (rotRand == Vector2.zero)
                    {
                        localTangent = new Vector3(local.z, 0f, -local.x);
                    }
                    else
                    {
                        float rx = (R.Value(p.m_RandomSeed, R.Force + 9) * 2f - 1f) * Mathf.Clamp01(rotRand.x);
                        float rz = (R.Value(p.m_RandomSeed, R.Force + 10) * 2f - 1f) * Mathf.Clamp01(rotRand.y);
                        var axis = Quaternion.Euler(rx * 180f, 0f, rz * 180f) * Vector3.up;
                        localTangent = Vector3.Cross(axis, local);
                    }
                    var tangent = t.TransformVector(localTangent);
                    var target = toWorld.inverseDoublePrecision.MultiplyVector(tangent).normalized * (rotationSpeed * multiplier);
                    velocity += (target - velocity) * (attraction * multiplier * (30f * dt));
                    rotated = true;
                }
                float drag = field.m_Drag.Evaluate(age, r);
                if (drag != 0f)
                {
                    // A deceleration of drag along the velocity (measured), times the particle's
                    // cross-section and speed when asked.
                    var dragVelocity = Quaternion.Inverse(worldToSim) * ((rotated ? velocity : p.m_Velocity) + p.m_AnimatedVelocity);
                    // A rotating field has already applied its direction to the stored velocity.
                    float speed = dragVelocity.magnitude;
                    if (speed > 0f)
                    {
                        if (field.multiplyDragByParticleSize)
                        {
                            var size = CurrentSize3D(ref p);
                            float radius = Mathf.Max(size.x, Mathf.Max(size.y, size.z)) * 0.5f;
                            drag *= Mathf.PI * radius * radius;
                        }
                        if (field.multiplyDragByParticleVelocity) drag *= speed;
                        accel -= dragVelocity / speed * drag;
                    }
                }
                total += accel;
                // The vector field: the stored velocity relaxes toward the field's texel at the
                // particle (nearest, over the field's range) times its speed, as the rotation does
                // toward its tangent (Unity 6000.0.71f1, tests/projects/particlecollision field/*).
                // Only a positive attraction acts; the blend is not clamped (a negative attraction
                // does nothing); the field does not act in the system's first step.
                var vectorField = field.vectorField;
                if (vectorField != null && multiplier > 0f && m_SteppedOnce)
                {
                    float fieldAttraction = field.m_VectorFieldAttraction.Evaluate(age, r);
                    if (fieldAttraction > 0f)
                    {
                        var texels = field.VectorFieldTexels(vectorField, out int width, out int height, out int depth);
                        if (texels != null)
                        {
                            velocity += worldToSim * (total * (multiplier * dt));
                            total = Vector3.zero;
                            float range = Mathf.Max(field.endRange, 1e-6f);
                            float yRange = field.shape == ParticleSystemForceFieldShape.Cylinder && field.length > 1e-6f
                                ? field.length * 0.5f
                                : range;
                            int Index(float coordinate, int size, float extent) => Mathf.Clamp((int)(size * (coordinate * (0.5f / extent) + 0.5f)), 0, size - 1);
                            var texel = texels[Index(local.x, width, range) + width * (Index(local.y, height, yRange) + height * Index(local.z, depth, range))];
                            float fieldSpeed = field.m_VectorFieldSpeed.Evaluate(age, r);
                            var fieldTarget = toWorld.inverseDoublePrecision.MultiplyVector(t.rotation * (new Vector3(texel.r, texel.g, texel.b) * fieldSpeed));
                            velocity += (fieldTarget - velocity) * (fieldAttraction * multiplier * (30f * dt));
                            rotated = true;
                        }
                    }
                }
            }
            // Wind zones, by layer only: the influence list holds force fields (measured).
            if (X.influenceFilter != ParticleSystemGameObjectFilter.List)
            {
                foreach (var zone in WindZone.All)
                {
                    if (zone == null || (X.influenceMask.value & (1 << zone.gameObject.layer)) == 0) continue;
                    total += zone.Acceleration(world, Time.time);
                }
            }
            velocity += worldToSim * (total * (multiplier * dt));
        }

        bool Influences(ParticleSystemForceField field)
        {
            var X = m_ExternalForces;
            bool inMask = (X.influenceMask.value & (1 << field.gameObject.layer)) != 0;
            bool inList = X.influences.Contains(field);
            switch (X.influenceFilter)
            {
                case ParticleSystemGameObjectFilter.List: return inList;
                case ParticleSystemGameObjectFilter.LayerMaskAndList: return inMask || inList;
                default: return inMask;
            }
        }
    }
}
