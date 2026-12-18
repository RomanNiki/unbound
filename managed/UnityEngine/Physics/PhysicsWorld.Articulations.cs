using System.Collections.Generic;
using Unbound.Box3D;
using UnityEngine;

namespace Unbound.Runtime
{
    internal static unsafe partial class PhysicsWorld
    {
        internal sealed class ArticulationTree
        {
            internal readonly List<ArticulationBody> Members;
            internal ulong Handle;
            internal ulong[] Links;
            internal bool Remove, HasStepped, SettingsDirty, MassDirty;

            internal ArticulationTree(List<ArticulationBody> members) => Members = members;
        }

        internal static ArticulationBody FindArticulation(Transform start, bool registeredOnly = false)
        {
            for (var t = start; t != null; t = t.m_Parent)
            {
                foreach (var component in t.m_GameObject.m_Components)
                    if (component is ArticulationBody body && !body.m_Destroyed && (!registeredOnly || body.m_Space != null))
                        return body;
            }
            return null;
        }

        static ArticulationBody ArticulationForCollider(Collider collider, Rigidbody rigidbody)
        {
            if (s_Space.Articulations.Count == 0 || collider is CharacterController) return null;
            var attached = FindArticulation(collider.transform, registeredOnly: true);
            if (attached == null || attached.m_Space != s_Space || attached.m_Link == 0) return null;
            return CloserColliderBody(collider, rigidbody, attached) as ArticulationBody;
        }

        internal static Component AuthoredColliderBody(Collider collider)
        {
            bool measured = Compat.ArticulationPhysicsMeasured;
            if (measured && (!collider.enabled || collider.m_GameObject?.activeInHierarchy != true)) return null;
            var rigidbody = FindRigidbody(collider, registeredOnly: false);
            if (!measured || collider is CharacterController) return rigidbody;
            return CloserColliderBody(collider, rigidbody, FindArticulation(collider.transform));
        }

        static Component CloserColliderBody(Collider collider, Rigidbody rigidbody, ArticulationBody articulation)
        {
            if (articulation == null) return rigidbody;
            if (rigidbody == null) return articulation;
            for (var t = collider.transform; t != null; t = t.m_Parent)
            {
                if (t == rigidbody.transform) return rigidbody;
                if (t == articulation.transform) return articulation;
            }
            return null;
        }

        static ulong s_NextArticulationOrder;
        static readonly List<ArticulationBody> s_SortedArticulations = new List<ArticulationBody>();
        static readonly List<ArticulationBody> s_PendingArticulations = new List<ArticulationBody>();

        static bool IsNonConvexCollider(Collider collider) =>
            collider is TerrainCollider || (collider is MeshCollider mc && !mc.m_Convex);

        internal static void ArticulationHierarchyChanged(Transform moved = null, Transform oldParent = null)
        {
            if (moved != null && ReferenceEquals(moved.m_Parent, oldParent)) return;
            bool any = Mark(s_Default);
            foreach (var space in s_Locals) any |= Mark(space);
            if (moved != null && moved.m_GameObject.ActiveInHierarchyNoThrow)
            {
                if (Compat.ArticulationPhysicsMeasured)
                {
                    // Reparenting a nonconvex collider that already has a live shape (e.g. a static
                    // MeshCollider or TerrainCollider moving under an ArticulationBody) must rebuild
                    // it. Colliders without an active shape are left unchanged until toggled or
                    // re-enabled (matches Unity 6000.0.71f1, articulation-nonconvex */lifecycle-hits).
                    MarkSubtreeNonConvexCollidersDirty(moved, requireShape: true);
                }
                if (any)
                {
                    var newParent = FindArticulation(moved.m_Parent, registeredOnly: true);
                    var oldParentArt = FindArticulation(oldParent, registeredOnly: true);
                    if (!ReferenceEquals(newParent, oldParentArt))
                    {
                        if (Compat.ArticulationPhysicsMeasured) StampSubtreeLinkOrder(moved);
                        if (newParent != null) MatchSubtreeArticulations(moved, newParent);
                    }
                }
            }

            static bool Mark(Space space)
            {
                if (space.Articulations.Count == 0) return false;
                space.ArticulationsDirty = space.StructureDirty = true;
                return true;
            }
        }

        static void StampSubtreeLinkOrder(Transform current)
        {
            if (current == null || current.m_GameObject == null || current.m_GameObject.m_Destroyed) return;
            var components = current.m_GameObject.m_Components;
            for (int i = 0; i < components.Count; i++)
                if (components[i] is ArticulationBody body && !body.m_Destroyed && body.m_Space != null)
                    body.m_LinkOrder = ++s_NextArticulationOrder;
            foreach (var child in current.m_Children)
                if (child.m_GameObject.ActiveInHierarchyNoThrow)
                    StampSubtreeLinkOrder(child);
        }

        static void MarkSubtreeNonConvexCollidersDirty(Transform current, bool requireShape)
        {
            if (current == null || current.m_GameObject == null || current.m_GameObject.m_Destroyed) return;
            var components = current.m_GameObject.m_Components;
            for (int i = 0; i < components.Count; i++)
            {
                if (components[i] is Collider col && !col.m_Destroyed && col.m_Registered
                    && (!requireShape || col.m_Shape != 0) && IsNonConvexCollider(col))
                {
                    col.m_ShapeDirty = true;
                    SpaceOf(col.m_GameObject).StructureDirty = true;
                }
            }
            foreach (var child in current.m_Children)
                if (child.m_GameObject.ActiveInHierarchyNoThrow)
                    MarkSubtreeNonConvexCollidersDirty(child, requireShape);
        }

        internal static void MatchArticulationChildren(Transform parentTransform, ArticulationBody newParent)
        {
            if (parentTransform == null || newParent == null) return;
            foreach (var child in parentTransform.m_Children)
                if (child.m_GameObject.ActiveInHierarchyNoThrow)
                    MatchSubtreeArticulations(child, newParent);
        }

        static void MatchSubtreeArticulations(Transform current, ArticulationBody newParent)
        {
            foreach (var component in current.m_GameObject.m_Components)
                if (component is ArticulationBody body && !body.m_Destroyed && body.m_Space != null)
                {
                    if (SpaceOf(newParent.m_GameObject) == SpaceOf(body.m_GameObject))
                        body.MatchAnchorsTo(newParent);
                    // Descendants below an articulation body keep that body as their parent.
                    return;
                }
            foreach (var child in current.m_Children)
                if (child.m_GameObject.ActiveInHierarchyNoThrow)
                    MatchSubtreeArticulations(child, newParent);
        }

        static void ClearArticulations(Space space)
        {
            foreach (var tree in space.ArticulationTrees.Values)
            {
                foreach (var actor in tree.Links) s_ByActor.Remove(actor);
                foreach (var body in tree.Members)
                    if (ReferenceEquals(body.m_Tree, tree))
                    {
                        body.m_Tree = null;
                        body.SetNativeLink(0);
                    }
            }
            foreach (var body in space.Articulations) body.m_Space = null;
            space.ArticulationTrees.Clear();
            space.Articulations.Clear();
            space.ArticulationsDirty = space.ArticulationMassDirty = space.ArticulationSettingsDirty = false;
        }

        internal static void Add(ArticulationBody body)
        {
            if (!Compat.ArticulationPhysicsMeasured)
            {
                Stubs.NotImplemented("UnityEngine.ArticulationBody simulation");
                return;
            }
            if (body.m_Space != null) return;
            CompleteQueryJobs();
            using (Enter(SpaceOf(body.m_GameObject)))
            {
                EnsureWorld();
                body.m_Space = s_Space;
                body.m_LinkOrder = ++s_NextArticulationOrder;
                s_Space.Articulations.Add(body);
                NotifyContactTopologyChanged();
                body.Changed();
                MarkSubtreeNonConvexCollidersDirty(body.m_GameObject.m_Transform, requireShape: false);
            }
        }

        internal static void Remove(ArticulationBody body, bool matchChildren = true)
        {
            var space = body.m_Space;
            if (space == null) return;
            CompleteQueryJobs();
            space.Articulations.Remove(body);
            NotifyContactTopologyChanged();
            body.m_Space = null;
            // The source tree still owns its native handles until its shapes have been retired.
            // The component can register in another space before the source flush runs.
            body.m_Tree = null;
            body.SetNativeLink(0);
            body.m_ParentBody = null;
            body.m_BuiltAnchorParent = null;
            space.ArticulationsDirty = space.StructureDirty = true;
            if (Compat.ArticulationPhysicsMeasured && body.m_GameObject != null && !body.m_GameObject.m_Destroyed)
                MarkSubtreeNonConvexCollidersDirty(body.m_GameObject.m_Transform, requireShape: false);
            if (matchChildren && !body.m_Destroyed && !body.m_GameObject.m_Destroyed
                && body.m_GameObject.ActiveInHierarchyNoThrow
                && body.m_GameObject.m_Transform.m_Parent is { } parent)
            {
                var grandparent = FindArticulation(parent, registeredOnly: true);
                if (grandparent != null) MatchArticulationChildren(body.m_GameObject.m_Transform, grandparent);
            }
        }

        internal static int ArticulationDofStarts(ArticulationBody body, List<int> starts)
        {
            if (body.m_Tree == null) return 0;
            int offset = 0;
            foreach (var member in body.m_Tree.Members)
            {
                starts.Add(offset);
                // A movable base contributes six coordinates before the reduced joints.
                offset += member.m_ParentBody != null ? member.CountDofs() : member.immovable ? 0 : 6;
            }
            return offset;
        }

        static void FlushArticulations()
        {
            if (!s_Space.ArticulationsDirty) return;
            s_Space.ArticulationsDirty = false;
            s_AttachmentDirty = true;

            var groups = new Dictionary<ArticulationBody, List<ArticulationBody>>();
            var roots = new Dictionary<ArticulationBody, ArticulationBody>();
            foreach (var body in s_Space.Articulations)
            {
                var parent = FindArticulation(body.transform.m_Parent, registeredOnly: true);
                if (parent?.m_Space != s_Space) parent = null;
                if (!ReferenceEquals(parent, body.m_ParentBody))
                {
                    body.m_Changed = true;
                    body.m_BuiltAnchorParent = null;
                }
                body.m_ParentBody = parent;
            }
            // Visit parents first, preserving existing tree link order ahead of newly attached
            // subtrees (matches Unity 6000.0.71f1, articulation-topology reparent/*).
            s_SortedArticulations.Clear();
            s_SortedArticulations.AddRange(s_Space.Articulations);
            if (Compat.ArticulationPhysicsMeasured)
                s_SortedArticulations.Sort(static (a, b) => a.m_LinkOrder.CompareTo(b.m_LinkOrder));
            s_PendingArticulations.Clear();
            for (int idx = 0; idx < s_SortedArticulations.Count; idx++)
            {
                var body = s_SortedArticulations[idx];
                if (roots.ContainsKey(body)) continue;
                s_PendingArticulations.Clear();
                var current = body;
                ArticulationBody root = null;
                while (current != null && !roots.TryGetValue(current, out root))
                {
                    s_PendingArticulations.Add(current);
                    current = current.m_ParentBody;
                }
                if (root == null)
                {
                    root = s_PendingArticulations[s_PendingArticulations.Count - 1];
                    groups.Add(root, new List<ArticulationBody>());
                }
                var members = groups[root];
                for (int i = s_PendingArticulations.Count - 1; i >= 0; i--)
                {
                    roots.Add(s_PendingArticulations[i], root);
                    members.Add(s_PendingArticulations[i]);
                }
            }
            s_SortedArticulations.Clear();
            s_PendingArticulations.Clear();

            var oldTrees = s_Space.ArticulationTrees;
            var preservedVel = Compat.ArticulationPhysicsMeasured ? new Dictionary<ArticulationBody, (Vector3 Lin, Vector3 Ang)>() : null;
            bool retiring = false;
            foreach (var pair in oldTrees)
            {
                var tree = pair.Value;
                tree.Remove = !groups.TryGetValue(pair.Key, out var members) || members.Count != tree.Members.Count;
                if (!tree.Remove)
                    for (int i = 0; i < members.Count; i++)
                        if (members[i].m_Changed || !ReferenceEquals(members[i], tree.Members[i]))
                        {
                            tree.Remove = true;
                            break;
                        }
                retiring |= tree.Remove;
                if (tree.Remove && preservedVel != null)
                {
                    // Links whose parent articulation did not change (and that remain in the same tree)
                    // keep their link linear/angular velocity when a sibling branch is added or removed
                    // (matches Unity 6000.0.71f1, articulation-topology reparent/detach-after-sib-vel,
                    // reparent/attach-root-c2-vel).
                    foreach (var body in tree.Members)
                    {
                        if (body.m_Link == 0 || body.m_Space != s_Space || body.m_Changed) continue;
                        if (roots.TryGetValue(body, out var newRoot) && ReferenceEquals(newRoot, pair.Key))
                        {
                            preservedVel[body] = (
                                B3.ua3_articulation_get_linear_velocity(body.m_Link),
                                B3.ua3_articulation_get_angular_velocity(body.m_Link));
                        }
                    }
                }
            }

            if (retiring) ForgetRetiringArticulationPairs();
            foreach (var collider in s_Colliders)
            {
                if (collider.m_ShapeArticulationTree?.Remove != true) continue;
                DestroyShape(collider);
                collider.m_AttachedArticulation = null;
                collider.m_ShapeArticulationTree = null;
                collider.m_ShapeDirty = true;
            }
            foreach (var pair in oldTrees)
            {
                var tree = pair.Value;
                if (!tree.Remove) continue;
                foreach (var actor in tree.Links) s_ByActor.Remove(actor);
                B3.ua3_articulation_destroy(s_World, tree.Handle);
                foreach (var body in tree.Members)
                    if (ReferenceEquals(body.m_Tree, tree))
                    {
                        body.m_Tree = null;
                        body.SetNativeLink(0);
                    }
                s_Space.ArticulationMassDirty = true;
            }

            var trees = new Dictionary<ArticulationBody, ArticulationTree>();
            foreach (var pair in groups)
            {
                var root = pair.Key;
                if (oldTrees.TryGetValue(root, out var reuse) && !reuse.Remove)
                {
                    trees.Add(root, reuse);
                    continue;
                }
                var tree = new ArticulationTree(pair.Value);
                BuildArticulation(tree);
                if (preservedVel != null && tree.Handle != 0)
                {
                    foreach (var body in tree.Members)
                    {
                        if (body.m_Link != 0 && preservedVel.TryGetValue(body, out var vel))
                        {
                            if (vel.Lin != Vector3.zero) B3.ua3_articulation_set_linear_velocity(body.m_Link, vel.Lin);
                            if (vel.Ang != Vector3.zero) B3.ua3_articulation_set_angular_velocity(body.m_Link, vel.Ang);
                        }
                    }
                }
                trees.Add(root, tree);
                tree.MassDirty = true;
                s_Space.ArticulationMassDirty = true;
            }
            s_Space.ArticulationTrees = trees;
        }

        static void ForgetRetiringArticulationPairs()
        {
            int survivors = 0;
            for (int index = 0; index < s_PairOrder.Count; index++)
            {
                var pair = s_PairOrder[index];
                if (Retiring(pair.A) || Retiring(pair.B)) s_Pairs.Remove(EventKey(pair.A, pair.B, pair.IsTrigger));
                else s_PairOrder[survivors++] = pair;
            }
            s_PairOrder.RemoveRange(survivors, s_PairOrder.Count - survivors);
            s_PublicContactPairs.RemoveWhere(static pair =>
            {
                if (!RetiringShape(pair.Item1) && !RetiringShape(pair.Item2)) return false;
                s_RetiredPublicContactPairs.Add(pair);
                return true;
            });

            static bool Retiring(Collider collider) => collider.m_ShapeArticulationTree?.Remove == true;
            static bool RetiringShape(ulong handle) => s_ByShape.TryGetValue(handle, out var collider) && Retiring(collider);
        }

        static void BuildArticulation(ArticulationTree tree)
        {
            var members = tree.Members;
            var root = members[0];
            var definitions = new B3.ArticulationLinkDef[members.Count];
            var handles = tree.Links = new ulong[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                var body = members[i];
                body.m_Index = i;
                body.m_Tree = tree;
                body.m_Changed = false;
                definitions[i] = body.Definition(body.m_ParentBody);
            }
            foreach (var body in members)
                if (body.UnsupportedSettings is { } reason)
                {
                    Stubs.NotImplemented($"ArticulationBody {reason} on '{body.name}'");
                    return;
                }
            fixed (B3.ArticulationLinkDef* data = definitions)
            fixed (ulong* links = handles)
                tree.Handle = B3.ua3_articulation_create(s_World, data, (uint)members.Count, root.immovable ? 1 : 0,
                    (uint)root.solverIterations, (uint)root.solverVelocityIterations, Physics.sleepThreshold, links);
            if (tree.Handle == 0)
            {
                Debug.LogError($"Unbound could not create the articulation rooted at '{root.name}'.", root);
                return;
            }
            for (int i = 0; i < members.Count; i++)
            {
                members[i].SetNativeLink(handles[i]);
                s_ByActor[handles[i]] = members[i];
            }
        }

        internal static void MarkArticulationMassDirty(ArticulationBody body)
        {
            if (body.m_Tree != null) body.m_Tree.MassDirty = true;
            if (body.m_Space is { } space) space.ArticulationMassDirty = true;
        }

        static void UpdateArticulationMass()
        {
            if (!s_Space.ArticulationMassDirty) return;
            s_Space.ArticulationMassDirty = false;
            foreach (var tree in s_Space.ArticulationTrees.Values) tree.MassDirty = false;
            foreach (var body in s_Space.Articulations)
                body.FlushMassIfDirty();
        }

        internal static void FlushArticulation(ArticulationBody body)
        {
            CompleteQueryJobs();
            if (s_Stepping) return;
            if (body.m_Space == null) return;
            if (s_Locals.Count > 0 && (s_MigrationPending ||
                !ReferenceEquals(SpaceOf(body.m_GameObject), body.m_Space) ||
                body.m_Space.StructureDirty || body.m_Space.ArticulationsDirty))
                Migrate();
            var space = body.m_Space;
            if (space == null) return;
            if (body.m_Link == 0 || space.StructureDirty || space.ArticulationsDirty)
            {
                if (space.World == 0)
                {
                    using (Enter(space)) EnsureWorld();
                }
                FlushSpace(space);
            }
            if (body.m_Link == 0) return;
            if (body.m_Tree is { MassDirty: true } massTree)
            {
                massTree.MassDirty = false;
                foreach (var member in massTree.Members)
                    member.FlushMassIfDirty();
            }
            else
            {
                body.FlushMassIfDirty();
            }
            if (body.m_Tree is { SettingsDirty: true } tree)
            {
                tree.SettingsDirty = false;
                foreach (var member in tree.Members)
                    if (member.m_SimulationSettingsDirty) member.ApplySimulationSettings();
            }
            else if (body.m_SimulationSettingsDirty)
            {
                body.ApplySimulationSettings();
            }
        }

        static void UpdateArticulationSettings()
        {
            if (!s_Space.ArticulationSettingsDirty) return;
            s_Space.ArticulationSettingsDirty = false;
            foreach (var tree in s_Space.ArticulationTrees.Values) tree.SettingsDirty = false;
            foreach (var body in s_Space.Articulations)
                if (body.m_SimulationSettingsDirty) body.ApplySimulationSettings();
        }

        static void WriteBackArticulations()
        {
            foreach (var tree in s_Space.ArticulationTrees.Values)
            {
                if (tree.Handle == 0) continue;
                tree.HasStepped = true;
                foreach (var body in tree.Members)
                {
                    if (body.m_Link == 0) continue;
                    B3.ua3_body_get_transform(body.m_Link, out var position, out var rotation);
                    var t = body.transform;
                    if (!SamePose(position, rotation, t.position, t.rotation))
                        t.SetPositionAndRotation(position, rotation);
                }
            }
        }
    }
}
